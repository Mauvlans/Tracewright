using System.Text.Json;
using Tracewright.Core.Model;

namespace Tracewright.Core.Collectors;

/// <summary>An NDIS filter's registration: binding ComponentId → service → driver file.</summary>
public record LwfRegistration(string ComponentId, string Service, string ImagePath, string Description);

/// <summary>Names each network-path driver by role (NIC driver, NDIS filter, WFP callout) so DPC/ISR stack modules can be
/// explained in plain words. Pure: Windows supplies the raw registry/adapter/import data.</summary>
public static class NetworkComponents
{
    // Windows' own WFP plumbing imports fwpkclnt too; it is the platform, not an add-on.
    private static readonly HashSet<string> WfpPlatform = new(StringComparer.OrdinalIgnoreCase)
        { "tcpip.sys", "netio.sys", "fwpkclnt.sys", "wfplwfs.sys", "afd.sys", "http.sys" };

    public static IReadOnlyList<LwfRegistration> ParseLwfRegistrationsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var items = r.ValueKind == JsonValueKind.Array ? r.EnumerateArray().ToArray() : r.ValueKind == JsonValueKind.Object ? [r] : [];
        return items.Select(o => new LwfRegistration(Str(o, "ComponentId"), Str(o, "Service"), Str(o, "ImagePath"), Str(o, "Description")))
            .Where(x => x.ComponentId.Length > 0 && x.ImagePath.Length > 0).ToArray();
    }

    public static IReadOnlyDictionary<string, (bool Enabled, int? Queues)> ParseRssJson(string json)
    {
        var map = new Dictionary<string, (bool, int?)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return map;
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        foreach (var o in r.ValueKind == JsonValueKind.Array ? r.EnumerateArray().ToArray() : r.ValueKind == JsonValueKind.Object ? [r] : [])
        {
            var name = Str(o, "Name");
            if (name.Length == 0) continue;
            var enabled = o.TryGetProperty("Enabled", out var e) && e.ValueKind == JsonValueKind.True;
            map[name] = (enabled, JsonNum.Int(o, "NumberOfReceiveQueues"));
        }
        return map;
    }

    public static IReadOnlyList<AdapterInfo> WithRss(IReadOnlyList<AdapterInfo> adapters, IReadOnlyDictionary<string, (bool Enabled, int? Queues)> rss) =>
        adapters.Select(a => rss.TryGetValue(a.Name, out var r) ? a with { RssEnabled = r.Enabled, RssQueues = r.Queues } : a).ToArray();

    public static IReadOnlyList<NetworkComponent> Build(IReadOnlyList<DriverInfo> drivers, IReadOnlyList<LwfBinding> bindings,
        IReadOnlyList<LwfRegistration> lwfs, IReadOnlyList<AdapterInfo> adapters, IEnumerable<string> wfpCalloutDriverPaths, string windowsDir)
    {
        var thirdParty = drivers.GroupBy(d => File(d.Path)).ToDictionary(g => g.Key, g => g.Any(d => d.ThirdParty), StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<(string, NetRole), NetworkComponent>();
        void Add(string file, NetRole role, string name)
        {
            if (file.Length == 0 || result.ContainsKey((file, role))) return;
            result[(file, role)] = new NetworkComponent(file, role, name, thirdParty.GetValueOrDefault(file));
        }
        foreach (var a in adapters.Where(a => a.Physical && a.DriverFile is { Length: > 0 }))
            Add(a.DriverFile!.ToLowerInvariant(), NetRole.NicDriver, a.Description);
        // Binding display names are already localized; registry Description can be an unresolved "@file,-id" resource.
        var bound = bindings.Where(b => b.Enabled).GroupBy(b => b.ComponentId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().DisplayName, StringComparer.OrdinalIgnoreCase);
        foreach (var l in lwfs.Where(l => bound.ContainsKey(l.ComponentId)))
            Add(File(InventoryParsers.NormalizeDriverPath(l.ImagePath, windowsDir)), NetRole.NdisFilter,
                bound[l.ComponentId] is { Length: > 0 } dn ? dn : !l.Description.StartsWith('@') && l.Description.Length > 0 ? l.Description : l.ComponentId);
        foreach (var p in wfpCalloutDriverPaths)
        {
            var f = File(p);
            if (!WfpPlatform.Contains(f))
                Add(f, NetRole.WfpCallout, drivers.FirstOrDefault(d => File(d.Path) == f)?.Name ?? f);
        }
        return result.Values.OrderBy(c => c.Role).ThenBy(c => c.DriverFile, StringComparer.Ordinal).ToArray();
    }

    public static string File(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..].Trim('"').ToLowerInvariant();

    private static string Str(JsonElement o, string p) => o.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}
