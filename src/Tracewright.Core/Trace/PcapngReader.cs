using System.Buffers.Binary;

namespace Tracewright.Core.Trace;

/// <summary>What the reader skipped: frames on links that are not Ethernet (Wi-Fi 802.11, VPN tunnels/raw IP), whose
/// bytes must never be decoded as Ethernet headers (that produced garbage "senders" on a Wi-Fi + WireGuard laptop).</summary>
public sealed class PcapngStats
{
    public long EthernetFrames { get; internal set; }
    public long WifiFramesConverted { get; internal set; }
    /// <summary>Wi-Fi frames pktmon recorded twice (same transmitter, addresses and sequence number).</summary>
    public long WifiDuplicatesDropped { get; internal set; }

    // pktmon on a MediaTek Wi-Fi 7 laptop recorded almost every received 802.11 frame twice, usually back to back and
    // always within ~1000 frames; deduping on addresses + sequence control brought 24.5 pkt/s down to PerfMon's 12.
    private const int WifiWindow = 1024;
    private readonly Queue<string> wifiOrder = new();
    private readonly HashSet<string> wifiSeen = new();

    internal bool SeenWifi(ReadOnlySpan<byte> f)
    {
        var key = Convert.ToHexString(f[4..24]); // a1, a2, a3, sequence control
        if (wifiSeen.Contains(key)) { WifiDuplicatesDropped++; return true; }
        wifiSeen.Add(key);
        wifiOrder.Enqueue(key);
        if (wifiOrder.Count > WifiWindow) wifiSeen.Remove(wifiOrder.Dequeue());
        return false;
    }
    public Dictionary<ushort, long> SkippedByLinkType { get; } = new();
    public long Skipped => SkippedByLinkType.Values.Sum();
}

/// <summary>Minimal pcapng reader (SHB/IDB/EPB/SPB) for the captures <c>pktmon etl2pcap</c> writes. Yields only frames
/// from Ethernet interfaces (link type 1); nothing is kept beyond the enumeration.</summary>
public static class PcapngReader
{
    public const ushort LinkEthernet = 1;

    private const uint Shb = 0x0A0D0D0A, Idb = 1, Spb = 3, Epb = 6;
    private const uint Magic = 0x1A2B3C4D;

    public static IEnumerable<ReadOnlyMemory<byte>> ReadFrames(Stream s, PcapngStats? stats = null)
    {
        stats ??= new PcapngStats();
        var linkTypes = new List<ushort>();
        var header = new byte[8];
        var bigEndian = false;
        var snapLens = new List<uint>();
        var first = true;
        while (true)
        {
            if (!ReadExactly(s, header)) yield break;
            var rawType = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (first)
            {
                if (rawType != Shb) throw new InvalidDataException("Not a pcapng file (no section header block).");
                first = false;
            }
            if (rawType == Shb)
            {
                // Byte order comes from the magic in the first 4 body bytes.
                var magic = new byte[4];
                if (!ReadExactly(s, magic)) yield break;
                bigEndian = BinaryPrimitives.ReadUInt32BigEndian(magic) == Magic;
                if (!bigEndian && BinaryPrimitives.ReadUInt32LittleEndian(magic) != Magic)
                    throw new InvalidDataException("pcapng byte-order magic missing.");
                snapLens.Clear();
                linkTypes.Clear();
                var shbLen = U32(header.AsSpan(4), bigEndian);
                if (shbLen < 28 || !Skip(s, shbLen - 12)) yield break;
                continue;
            }
            var type = U32(header, bigEndian);
            var len = U32(header.AsSpan(4), bigEndian);
            if (len < 12 || len % 4 != 0 || len > 64 * 1024 * 1024) yield break; // corrupt or truncated: stop
            var body = new byte[len - 8];
            if (!ReadExactly(s, body)) yield break;
            var b = body.AsSpan(0, body.Length - 4);
            switch (type)
            {
                case Idb when b.Length >= 8:
                    linkTypes.Add(bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(b) : BinaryPrimitives.ReadUInt16LittleEndian(b));
                    snapLens.Add(U32(b[4..], bigEndian));
                    break;
                case Epb when b.Length >= 20:
                {
                    var iface = (int)U32(b, bigEndian);
                    var cap = (int)U32(b[12..], bigEndian);
                    if (cap < 0 || 20 + cap > b.Length || iface >= snapLens.Count) break;
                    var f = AsEthernet(body.AsMemory(20, cap), linkTypes[iface], stats);
                    if (f is { } eth) yield return eth;
                    break;
                }
                case Spb when b.Length >= 4 && snapLens.Count > 0:
                {
                    var orig = U32(b, bigEndian);
                    var cap = (int)Math.Min(Math.Min(orig, snapLens[0] == 0 ? uint.MaxValue : snapLens[0]), (uint)(b.Length - 4));
                    var f = AsEthernet(body.AsMemory(4, cap), linkTypes[0], stats);
                    if (f is { } eth) yield return eth;
                    break;
                }
            }
        }
    }

    private static ReadOnlyMemory<byte>? AsEthernet(ReadOnlyMemory<byte> frame, ushort linkType, PcapngStats st)
    {
        switch (linkType)
        {
            case LinkEthernet when LooksLikeRawIPv4(frame.Span):
                // Seen on a real Wi-Fi + WireGuard laptop: tunnel packets written under the Ethernet link type. A real
                // Ethernet frame cannot start with a valid IPv4 header (0x45.. as a destination MAC is a bogus multicast
                // address, and the header checksum must also match), so this test does not misfire on real traffic.
                Skip(st, 228);
                return null;
            case LinkEthernet when Wifi80211.ToEthernet(frame.Span) is { } wifi:
                if (st.SeenWifi(frame.Span)) return null;
                st.WifiFramesConverted++;
                return wifi;
            case LinkEthernet:
                st.EthernetFrames++;
                return frame;
            case 105 when Wifi80211.ToEthernet(frame.Span) is { } a:
                if (st.SeenWifi(frame.Span)) return null;
                st.WifiFramesConverted++;
                return a;
            case 127 when frame.Length >= 4 && BinaryPrimitives.ReadUInt16LittleEndian(frame.Span[2..]) is var rt && rt < frame.Length &&
                          Wifi80211.ToEthernet(frame.Span[rt..]) is { } b:
                if (st.SeenWifi(frame.Span[rt..])) return null;
                st.WifiFramesConverted++;
                return b;
            default:
                Skip(st, linkType); // non-data 802.11 frames, tunnels/raw IP, anything else: never decoded as Ethernet
                return null;
        }
    }

    public static bool LooksLikeRawIPv4(ReadOnlySpan<byte> f)
    {
        if (f.Length < 20 || f[0] >> 4 != 4) return false;
        var ihl = (f[0] & 0xF) * 4;
        if (ihl < 20 || f.Length < ihl) return false;
        uint sum = 0;
        for (var i = 0; i < ihl; i += 2) sum += (uint)(f[i] << 8 | f[i + 1]);
        while (sum >> 16 != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return sum == 0xFFFF;
    }

    private static void Skip(PcapngStats st, ushort linkType) =>
        st.SkippedByLinkType[linkType] = st.SkippedByLinkType.GetValueOrDefault(linkType) + 1;

    /// <summary>Plain words for the link types pktmon writes.</summary>
    public static string LinkName(ushort t) => t switch
    {
        105 or 127 or 163 => "Wi-Fi (802.11)",
        101 or 228 or 229 or 12 or 14 => "tunnel / raw IP (VPN)",
        0 or 108 => "loopback",
        _ => $"link type {t}",
    };

    private static uint U32(ReadOnlySpan<byte> b, bool be) =>
        be ? BinaryPrimitives.ReadUInt32BigEndian(b) : BinaryPrimitives.ReadUInt32LittleEndian(b);

    private static bool ReadExactly(Stream s, byte[] buf)
    {
        var read = 0;
        while (read < buf.Length)
        {
            var n = s.Read(buf, read, buf.Length - read);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private static bool Skip(Stream s, long n)
    {
        if (s.CanSeek) { if (s.Position + n > s.Length) return false; s.Seek(n, SeekOrigin.Current); return true; }
        var buf = new byte[Math.Min(n, 4096)];
        while (n > 0) { var r = s.Read(buf, 0, (int)Math.Min(n, buf.Length)); if (r == 0) return false; n -= r; }
        return true;
    }
}
