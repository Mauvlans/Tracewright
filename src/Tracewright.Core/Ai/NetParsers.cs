using System.Net;
using System.Text.Json;

namespace Tracewright.Core.Ai;

public record NetFacts(IReadOnlyDictionary<int, int[]> ListeningPorts, IReadOnlyDictionary<int, string[]> RemoteHosts);

public static class NetParsers
{
    /// <summary>Joins Get-NetTCPConnection with the DNS client cache: remote IP → names this PC recently resolved to it.
    /// Only host names are kept (no payload). A shared CDN IP can map to several names; all are kept.</summary>
    /// <param name="resolved">Addresses Tracewright itself resolved for the catalog's AI domains. DNS cache entries
    /// expire (often after 60 s) while connections stay open, so the cache alone misses long-running agents.</param>
    public static NetFacts Parse(string tcpJson, string dnsJson, IEnumerable<(string Name, string Ip)>? resolved = null)
    {
        var ipToNames = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, ip) in resolved ?? [])
        {
            if (!ipToNames.TryGetValue(ip, out var s)) ipToNames[ip] = s = new(StringComparer.OrdinalIgnoreCase);
            s.Add(name);
        }
        foreach (var d in Objects(dnsJson))
        {
            var type = JsonNum.Int(d, "Type") ?? 0;
            if (type is not (1 or 28)) continue; // A / AAAA
            var entry = Str(d, "Entry"); var data = Str(d, "Data");
            if (entry.Length == 0 || !IPAddress.TryParse(data, out _)) continue;
            if (!ipToNames.TryGetValue(data, out var set)) ipToNames[data] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(entry.TrimEnd('.'));
        }
        var listen = new Dictionary<int, SortedSet<int>>();
        var hosts = new Dictionary<int, SortedSet<string>>();
        foreach (var c in Objects(tcpJson))
        {
            var pid = JsonNum.Int(c, "OwningProcess") ?? -1;
            var state = JsonNum.Int(c, "State")?.ToString() ?? Str(c, "State");
            if (pid <= 0) continue;
            if (state is "2" or "Listen")
            {
                if (JsonNum.Int(c, "LocalPort") is { } port)
                    (listen.TryGetValue(pid, out var l) ? l : listen[pid] = []).Add(port);
            }
            else if (ipToNames.TryGetValue(Str(c, "RemoteAddress"), out var names))
                (hosts.TryGetValue(pid, out var h) ? h : hosts[pid] = new(StringComparer.OrdinalIgnoreCase)).UnionWith(names);
        }
        return new NetFacts(listen.ToDictionary(k => k.Key, k => k.Value.ToArray()), hosts.ToDictionary(k => k.Key, k => k.Value.ToArray()));
    }

    private static IEnumerable<JsonElement> Objects(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement.Clone();
        return r.ValueKind == JsonValueKind.Array ? r.EnumerateArray().ToArray() : r.ValueKind == JsonValueKind.Object ? [r] : [];
    }

    private static string Str(JsonElement o, string p) => o.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}
