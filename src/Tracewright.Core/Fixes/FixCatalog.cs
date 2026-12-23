using Tracewright.Core.Model;

namespace Tracewright.Core.Fixes;

/// <summary>Maps findings to fixes. Only changes Windows can undo exactly are applicable; everything else (driver updates,
/// uninstalling a product, finding the device that floods the LAN) is proposed with plain instructions.</summary>
public static class FixCatalog
{
    public const string RssEnable = "rss-enable", NdisFilterUnbind = "ndis-filter-unbind";

    public static IReadOnlyList<FixProposal> Propose(Evidence e, IReadOnlyList<Finding> findings)
    {
        var list = new List<FixProposal>();
        foreach (var f in findings)
        {
            switch (f.RuleId)
            {
                case "NET-004":
                    foreach (var a in e.Inventory.Adapters.Where(a => a.Up && a.Physical && (a.RssEnabled == false || a.RssQueues == 1)))
                        if (a.RssEnabled == false)
                            list.Add(new($"{RssEnable}:{a.Name}", f.RuleId, $"Turn on receive-side scaling on {a.Name}",
                                "Spreads incoming network work across CPU cores instead of one.", FixRisk.Low, RssEnable,
                                new Dictionary<string, string> { ["adapter"] = a.Name }, ResetsNetwork: true));
                    break;
                case "NET-003" when f.Subject is { } file:
                    var filter = e.Inventory.Network?.FirstOrDefault(c => c.Role == NetRole.NdisFilter && c.DriverFile == file);
                    if (filter is null) break;
                    foreach (var b in e.Inventory.Lwfs.Where(b => b.Enabled && b.DisplayName == filter.Name))
                    {
                        var adapter = e.Inventory.Adapters.FirstOrDefault(a => a.Name == b.Adapter);
                        if (adapter is not { Up: true, Physical: true }) continue;
                        list.Add(new($"{NdisFilterUnbind}:{b.Adapter}:{b.ComponentId}", f.RuleId,
                            $"Unbind \"{b.DisplayName}\" from {b.Adapter}",
                            "Takes the filter out of this adapter's packet path (same as unticking it in adapter Properties). " +
                            "The product that installed it may lose its network feature until it is re-bound.",
                            FixRisk.Medium, NdisFilterUnbind,
                            new Dictionary<string, string> { ["adapter"] = b.Adapter, ["componentId"] = b.ComponentId }, ResetsNetwork: true));
                    }
                    list.Add(Vendor(f, file));
                    break;
                case "NET-002" or "CPU-001" when f.Subject is { } driver:
                    list.Add(Vendor(f, driver));
                    break;
                case "NET-001":
                    list.Add(new("find-storm-source", f.RuleId, "Find and fix the device flooding the network",
                        "The storm comes from another device, so nothing on this PC can stop it. Unplug or power-cycle the device " +
                        "named in the finding (or the most recently added device), or ask your network admin to check the switch.",
                        FixRisk.Low, null, new Dictionary<string, string>()));
                    break;
                case "IDLE-001" when f.Subject is { } proc:
                    // Advice comes from the idle catalog when the process is known; never an automatic change (Adam,
                    // 2026-12-22: recommendations only; stopping someone's service is not something Tracewright should do).
                    var pc = e.Processes?.Top.FirstOrDefault(x => x.Name.Equals(proc, StringComparison.OrdinalIgnoreCase));
                    list.Add(new($"idle-process:{proc}", f.RuleId,
                        pc?.KnownAs is { } k ? $"{k}: what to do" : $"Find out what {proc} is doing",
                        pc?.Advice is { Length: > 0 } adv ? adv
                            : $"{proc}{(pc?.Company is { } co ? $" ({co})" : "")} kept working while the PC was idle. Close it, or turn off its start-up " +
                              "entry if you don't need it. If you don't recognise it, check its name and maker before removing anything.",
                        FixRisk.Low, null, new Dictionary<string, string> { ["process"] = proc }));
                    break;
                case "IDLE-002" when f.Subject is { } kdrv:
                    list.Add(Vendor(f, kdrv));
                    break;
                case "RDP-001" or "RDP-002" or "RDP-004" or "RDP-005":
                    var x = Presentation.RuleExplanations.For(f.RuleId);
                    list.Add(new($"remote:{f.RuleId}", f.RuleId, x.Headline, string.Join(" ", x.WhatToDo), FixRisk.Low, null, new Dictionary<string, string>()));
                    break;
                case "RDP-003":
                    list.Add(f.Subject is { } busyProc
                        ? new($"idle-process:{busyProc}", f.RuleId, $"Close or check {busyProc} inside the remote PC",
                            $"{busyProc} used the most CPU while the session was slow. Close it if you don't need it; if it is always busy, ask IT.",
                            FixRisk.Low, null, new Dictionary<string, string> { ["process"] = busyProc })
                        : new("remote:RDP-003", f.RuleId, "Free up or enlarge the remote PC", string.Join(" ", Presentation.RuleExplanations.For("RDP-003").WhatToDo),
                            FixRisk.Low, null, new Dictionary<string, string>()));
                    break;
                case "AI-001":
                    list.Add(new("close-ai-apps", f.RuleId, "Close or pause the AI apps listed",
                        "They are competing with your work for CPU, memory or GPU.", FixRisk.Low, null, new Dictionary<string, string>()));
                    break;
            }
        }
        return list.DistinctBy(p => p.FixId).ToArray();
    }

    /// <summary>Plain words for a recorded setting, e.g. "RSS off" instead of "enabled False".</summary>
    public static string Describe(string action, FixState s) => action switch
    {
        RssEnable => s.Values.GetValueOrDefault("enabled") == "True" ? "RSS on" : "RSS off",
        NdisFilterUnbind => s.Values.GetValueOrDefault("bound") == "True" ? "filter bound to the adapter" : "filter unbound",
        _ => string.Join(", ", s.Values.Select(kv => $"{kv.Key} = {kv.Value}")),
    };

    private static FixProposal Vendor(Finding f, string driver) =>
        new($"vendor-update:{driver}", f.RuleId, $"Update or remove the software that installed {driver}",
            "Driver problems are fixed by the vendor. Check for an update to the product, or uninstall it if you no longer use it.",
            FixRisk.Low, null, new Dictionary<string, string> { ["driver"] = driver });
}
