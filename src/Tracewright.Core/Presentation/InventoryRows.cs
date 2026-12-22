using Tracewright.Core.Model;

namespace Tracewright.Core.Presentation;

public record InventoryRow(string Layer, string Name, string Detail, string Vendor, bool ThirdParty, string Version);

public static class InventoryRows
{
    public const string Drivers = "Kernel drivers", MiniFilters = "File-system minifilters", Ndis = "Network filters (NDIS)",
        Adapters = "Network adapters", Wfp = "Network add-ons (WFP)";
    public static readonly IReadOnlyList<string> Layers = [Drivers, MiniFilters, Ndis, Wfp, Adapters];

    /// <summary>Flattens the inventory into one sortable/filterable table for the Drivers & filters screen.</summary>
    public static IReadOnlyList<InventoryRow> From(InventorySnapshot s)
    {
        var rows = new List<InventoryRow>();
        rows.AddRange(s.Drivers.Select(d => new InventoryRow(Drivers, d.Name, d.Path, d.Signer ?? "", d.ThirdParty, ShortVersion(d.Version))));
        // Minifilter vendor isn't in fltmc output; match to the driver of the same name when we have it.
        var byName = s.Drivers.GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        rows.AddRange(s.MiniFilters.Select(f =>
        {
            byName.TryGetValue(f.Name, out var d);
            return new InventoryRow(MiniFilters, f.Name, $"altitude {f.Altitude} · {f.Instances} instance(s)",
                d?.Signer ?? "", d?.ThirdParty ?? false, ShortVersion(d?.Version));
        }));
        var filterFiles = (s.Network ?? []).Where(c => c.Role == NetRole.NdisFilter).ToDictionary(c => c.Name, c => c.DriverFile, StringComparer.OrdinalIgnoreCase);
        rows.AddRange(s.Lwfs.Select(b => new InventoryRow(Ndis, b.DisplayName, $"{b.ComponentId} on {b.Adapter} · {(b.Enabled ? "enabled" : "disabled")}" +
                (filterFiles.TryGetValue(b.DisplayName, out var file) ? $" · {file}" : ""),
            "", !b.ComponentId.StartsWith("ms_", StringComparison.OrdinalIgnoreCase), "")));
        var byFile = s.Drivers.GroupBy(d => Collectors.NetworkComponents.File(d.Path)).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        rows.AddRange((s.Network ?? []).Where(c => c.Role == NetRole.WfpCallout).Select(c =>
        {
            byFile.TryGetValue(c.DriverFile, out var d);
            return new InventoryRow(Wfp, c.DriverFile, "hooks network traffic via Windows Filtering Platform (WFP)" + (d is null ? "" : $" · {d.Path}"),
                d?.Signer ?? "", c.ThirdParty, ShortVersion(d?.Version));
        }));
        rows.AddRange(s.Adapters.Select(a => new InventoryRow(Adapters, a.Name, $"{a.Description} · {(a.Up ? "up" : "down")} · {(a.Physical ? "physical" : "virtual")}" +
                (a.DriverFile is null ? "" : $" · {a.DriverFile}") + (a.RssEnabled is null ? "" : a.RssEnabled.Value ? $" · RSS on{(a.RssQueues is { } q ? $" ({q} queues)" : "")}" : " · RSS off"),
            "", false, a.LinkSpeedBps > 0 ? $"{a.LinkSpeedBps / 1e6:0} Mbps" : "")));
        // Third-party first: that is what people come to this screen to find.
        return rows.OrderByDescending(r => r.ThirdParty).ThenBy(r => r.Layer, StringComparer.Ordinal)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>"10.0.26100.1 (WinBuild.160101.0800)" → "10.0.26100.1".</summary>
    private static string ShortVersion(string? v) => string.IsNullOrWhiteSpace(v) ? "" : v.Trim().Split(' ')[0];
}
