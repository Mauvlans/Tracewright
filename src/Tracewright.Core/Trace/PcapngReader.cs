using System.Buffers.Binary;

namespace Tracewright.Core.Trace;

/// <summary>Minimal pcapng reader (SHB/IDB/EPB/SPB) for the Ethernet captures <c>pktmon etl2pcap</c> writes.
/// Returns frame bytes only; nothing is kept beyond the enumeration.</summary>
public static class PcapngReader
{
    private const uint Shb = 0x0A0D0D0A, Idb = 1, Spb = 3, Epb = 6;
    private const uint Magic = 0x1A2B3C4D;

    public static IEnumerable<ReadOnlyMemory<byte>> ReadFrames(Stream s)
    {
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
                    snapLens.Add(U32(b[4..], bigEndian));
                    break;
                case Epb when b.Length >= 20:
                {
                    var iface = (int)U32(b, bigEndian);
                    var cap = (int)U32(b[12..], bigEndian);
                    if (cap < 0 || 20 + cap > b.Length || iface >= snapLens.Count) break;
                    yield return body.AsMemory(20, cap);
                    break;
                }
                case Spb when b.Length >= 4 && snapLens.Count > 0:
                {
                    var orig = U32(b, bigEndian);
                    var cap = (int)Math.Min(Math.Min(orig, snapLens[0] == 0 ? uint.MaxValue : snapLens[0]), (uint)(b.Length - 4));
                    yield return body.AsMemory(4, cap);
                    break;
                }
            }
        }
    }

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
