using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tracewright.Core.Report;

/// <summary>
/// Packs a run folder's JSON files into a zip for sharing (for example on a public GitHub issue). By default it
/// redacts network identities:
/// <list type="bullet">
/// <item>IP addresses become <c>private-ip-1</c>, <c>public-ip-2</c>, <c>link-local-ip-3</c> or <c>ipv6-4</c>. The kind is
/// kept because it matters for diagnosis.</item>
/// <item>MAC addresses keep their vendor prefix (OUI) and lose the rest: <c>ac:8b:a9:xx:xx:01</c>.</item>
/// </list>
/// The same address gets the same name in every file, so the evidence still lines up. The mapping is not written
/// anywhere. Driver and file versions such as <c>10.0.1.42</c> look like IPs, so values under a "version" key are left
/// alone. Run folders don't contain the computer name or user name (the CLI prints the host but doesn't store it).
/// Traces (.etl/.pcapng) are never included: they can contain packet headers from the whole LAN.
/// </summary>
public static partial class RunExport
{
    public static readonly string[] Files = ["report.json", "findings.json", "evidence.json", "inventory.json", "fixes.json"];

    [GeneratedRegex(@"(?<![\w.:])(?:\d{1,3}\.){3}\d{1,3}(?![\w.])")]
    private static partial Regex Ipv4Rx();
    [GeneratedRegex(@"(?<![\w:])(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}(?![\w:])")]
    private static partial Regex MacRx();
    // Loose candidate (hex groups with 2+ colons); IPAddress.TryParse decides. Times like 00:00:08.69 are followed by '.'.
    [GeneratedRegex(@"(?<![\w:.])[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?:%\w+)?(?![\w:.])")]
    private static partial Regex Ipv6Rx();

    public sealed record Result(string ZipPath, IReadOnlyList<string> Files, int AddressesRedacted, int MacsRedacted);

    public static Result Create(string runDir, string zipPath, bool redact = true)
    {
        var map = new Redactor();
        var included = new List<string>();
        var tmp = zipPath + ".tmp";
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            foreach (var name in Files)
            {
                var path = Path.Combine(runDir, name);
                if (!File.Exists(path)) continue;
                var text = File.ReadAllText(path);
                if (redact)
                {
                    var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true });
                    text = map.Apply(node)?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "null";
                }
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using (var w = new StreamWriter(entry.Open(), new UTF8Encoding(false))) w.Write(text);
                included.Add(name);
            }
            if (included.Count == 0) throw new FileNotFoundException($"No run files in {runDir}.");
            var readme = zip.CreateEntry("README.txt");
            using var rw = new StreamWriter(readme.Open(), new UTF8Encoding(false));
            rw.Write(redact
                ? $"Tracewright run export ({Path.GetFileName(runDir)}), redacted.\nIP addresses were replaced by private-ip-N / public-ip-N / link-local-ip-N / ipv6-N, and MAC addresses keep only the vendor prefix.\nThe same address has the same name in every file. Traces are not included.\n"
                : $"Tracewright run export ({Path.GetFileName(runDir)}), NOT redacted: it contains IP and MAC addresses from this network.\n");
        }
        File.Move(tmp, zipPath, overwrite: true);
        return new Result(zipPath, included, map.Addresses, map.Macs);
    }

    private sealed class Redactor
    {
        private readonly Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase);
        private int ipN, macN;
        public int Addresses => ipN;
        public int Macs => macN;

        public JsonNode? Apply(JsonNode? n, string? key = null)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var (k, v) in o.ToList()) o[k] = Apply(v?.DeepClone(), k);
                    return o;
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++) a[i] = Apply(a[i]?.DeepClone(), key);
                    return a;
                case JsonValue v when v.TryGetValue<string>(out var s):
                    if (key is not null && key.Contains("version", StringComparison.OrdinalIgnoreCase)) return v;
                    var r = Text(s);
                    return ReferenceEquals(r, s) ? v : JsonValue.Create(r);
                default:
                    return n;
            }
        }

        public string Text(string s)
        {
            var r = MacRx().Replace(s, m => Name(m.Value, Mac));
            // Group addresses (239.255.255.250 SSDP, ff02::fb mDNS, 255.255.255.255) name protocols, not hosts: kept.
            r = Ipv6Rx().Replace(r, m => IPAddress.TryParse(m.Value.Split('%')[0], out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                && !ip.IsIPv6Multicast && !IPAddress.IPv6Loopback.Equals(ip) && !IPAddress.IPv6Any.Equals(ip)
                ? Name(ip.ToString(), _ => $"ipv6-{++ipN}") : m.Value);
            r = Ipv4Rx().Replace(r, m => IPAddress.TryParse(m.Value, out var ip) && Kind(ip) is var k && k is not ("multicast" or "broadcast" or "unspecified")
                ? Name(ip.ToString(), _ => $"{k}-ip-{++ipN}") : m.Value);
            return r == s ? s : r;
        }

        private string Name(string value, Func<string, string> make)
        {
            var k = value.Replace('-', ':').ToLowerInvariant();
            if (!names.TryGetValue(k, out var n)) names[k] = n = make(k);
            return n;
        }

        private string Mac(string mac) => $"{mac[..8]}:xx:xx:{++macN:x2}";

        private static string Kind(IPAddress ip)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 169 && b[1] == 254) return "link-local";
            if (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || b[0] == 127 || (b[0] == 100 && b[1] is >= 64 and <= 127)) return "private";
            if (b[0] >= 224 && b[0] <= 239) return "multicast"; // group addresses (239.255.255.250 SSDP) identify protocols, not hosts
            if (b[0] == 255 || (b[3] == 255 && b[0] is 10 or 172 or 192)) return "broadcast";
            if (b.All(x => x == 0)) return "unspecified";
            if (b[0] == 198 && b[1] is 18 or 19) return "benchmark";
            return "public";
        }
    }
}
