using System.Net;

namespace Tracewright.Core.Trace;

/// <param name="Source">Source IP (ARP: sender IP), or the source MAC for non-IP frames.</param>
/// <param name="Protocol">The source's most frequent non-unicast protocol.</param>
public record PacketSource(string Source, string Mac, string Protocol, double Pps, double SharePercent, long Frames,
    IReadOnlyDictionary<string, long> Protocols);

/// <summary>Aggregate counts only: no payload, no unicast addresses, no frame bytes.</summary>
/// <param name="TotalFrames">Frames received (sent by other machines). Frames this PC sent are excluded, so rates match
/// PerfMon's "Packets Received" counters; pktmon itself records both directions without a direction flag.</param>
public record PacketDigest(double WindowSeconds, long TotalFrames, long NonUnicastFrames, double NonUnicastPps, double UnicastPps,
    IReadOnlyList<PacketSource> Sources, long SentFramesExcluded = 0, string Method = "pktmon")
{
    public const int MaxSources = 10;

    public static PacketDigest FromFrames(IEnumerable<ReadOnlyMemory<byte>> frames, double windowSeconds, IEnumerable<string>? localMacs = null)
    {
        var local = new HashSet<string>((localMacs ?? []).Select(NormalizeMac), StringComparer.Ordinal);
        long total = 0, nonUnicast = 0, sent = 0;
        var bySource = new Dictionary<string, (string Mac, Dictionary<string, long> Protocols)>(StringComparer.Ordinal);
        foreach (var f in frames)
        {
            var b = f.Span;
            if (b.Length < 14) continue;
            var srcMac = Convert.ToHexString(b.Slice(6, 6));
            if (local.Contains(srcMac)) { sent++; continue; }
            total++;
            if ((b[0] & 1) == 0) continue; // group bit clear → unicast
            nonUnicast++;
            var (source, protocol) = Classify(b);
            var mac = Convert.ToHexString(b.Slice(6, 6)).ToLowerInvariant();
            mac = string.Join(':', Enumerable.Range(0, 6).Select(i => mac.Substring(i * 2, 2)));
            source ??= mac;
            if (!bySource.TryGetValue(source, out var acc)) bySource[source] = acc = (mac, new Dictionary<string, long>(StringComparer.Ordinal));
            acc.Protocols[protocol] = acc.Protocols.GetValueOrDefault(protocol) + 1;
        }
        var w = windowSeconds > 0 ? windowSeconds : 1;
        var sources = bySource.Select(kv =>
            {
                var frames = kv.Value.Protocols.Values.Sum();
                var ordered = kv.Value.Protocols.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).ToArray();
                return new PacketSource(kv.Key, kv.Value.Mac, ordered[0].Key, Math.Round(frames / w, 1),
                    Math.Round(100.0 * frames / nonUnicast, 1), frames, ordered.ToDictionary(p => p.Key, p => p.Value));
            })
            .OrderByDescending(s => s.Frames).ThenBy(s => s.Source, StringComparer.Ordinal).Take(MaxSources).ToArray();
        return new PacketDigest(windowSeconds, total, nonUnicast, Math.Round(nonUnicast / w, 1), Math.Round((total - nonUnicast) / w, 1), sources, sent);
    }

    /// <summary>"52-54-00-11-22-33", "52:54:00:11:22:33" or "525400112233" → "525400112233".</summary>
    public static string NormalizeMac(string mac) => new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    private static (string? Source, string Protocol) Classify(ReadOnlySpan<byte> b)
    {
        var off = 12;
        int etherType = b[off] << 8 | b[off + 1];
        while (etherType is 0x8100 or 0x88A8 && b.Length >= off + 6) { off += 4; etherType = b[off] << 8 | b[off + 1]; }
        off += 2;
        var p = b[off..];
        switch (etherType)
        {
            case 0x0806 when p.Length >= 18:
                return (new IPAddress(p.Slice(14, 4)).ToString(), "ARP");
            case 0x0800 when p.Length >= 20:
            {
                var ihl = (p[0] & 0x0f) * 4;
                var src = new IPAddress(p.Slice(12, 4)).ToString();
                var proto = p[9];
                if (proto == 2) return (src, "IGMP");
                if (proto == 17 && p.Length >= ihl + 4) return (src, Udp(p[ihl + 2] << 8 | p[ihl + 3]));
                return (src, proto == 1 ? "ICMP" : $"IP proto {proto}");
            }
            case 0x86DD when p.Length >= 40:
            {
                var src = new IPAddress(p.Slice(8, 16)).ToString();
                var next = p[6];
                if (next == 17 && p.Length >= 44) return (src, Udp(p[42] << 8 | p[43]));
                return (src, next == 58 ? "ICMPv6" : $"IPv6 next {next}");
            }
            default:
                return (null, $"EtherType 0x{etherType:X4}");
        }
    }

    private static string Udp(int port) => port switch
    {
        5353 => "mDNS",
        1900 => "SSDP",
        5355 => "LLMNR",
        137 or 138 => "NetBIOS",
        67 or 68 => "DHCP",
        546 or 547 => "DHCPv6",
        3702 => "WS-Discovery",
        10001 => "Ubiquiti discovery",
        _ => $"UDP {port}",
    };
}
