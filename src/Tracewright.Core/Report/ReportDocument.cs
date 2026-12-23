using Tracewright.Core.Engine;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;

namespace Tracewright.Core.Report;

public record MachineFacts(double UptimeMinutes, bool PreGate, double GateMinutes);
public record InventorySummary(int Drivers, int ThirdPartyDrivers, int MiniFilters, int NdisFilters, int Adapters,
    IReadOnlyDictionary<string, string> Unavailable);

/// <summary>The single JSON document printed by --json and written as report.json.</summary>
public record ReportDocument(string SchemaVersion, string RunId, string Symptom, string Depth, string PlaybookHash,
    MachineFacts Machine, IReadOnlyList<Finding> Findings, IReadOnlyList<string> Gaps, InventorySummary InventorySummary,
    int ExitCode, Tracewright.Core.Ai.AiSnapshot? Ai = null, Tracewright.Core.Trace.TraceDigest? Trace = null, string? ToolVersion = null,
    Tracewright.Core.Reasoning.NarrationResult? Narration = null, Tracewright.Core.Collectors.ProcessCpuSnapshot? Processes = null,
    Tracewright.Core.Remote.RemoteDisplaySnapshot? Remote = null)
{
    /// <summary>Tracewright version that produced the run (so uploaded runs can be matched to a build).</summary>
    public static string CurrentVersion => typeof(ReportDocument).Assembly.GetName().Version?.ToString(3) ?? "unknown";

    public static ReportDocument Create(string runId, DiagnoseRequest r, Playbook p, Evidence e,
        IReadOnlyList<Finding> findings, int exit, double gateMinutes) =>
        new("1", runId, p.Id, r.Depth, p.ContentHash,
            new MachineFacts(Math.Round(e.Uptime.TotalMinutes, 1), e.PreGate, gateMinutes),
            findings, e.Gaps ?? [],
            new InventorySummary(e.Inventory.Drivers.Count, e.Inventory.Drivers.Count(d => d.ThirdParty),
                e.Inventory.MiniFilters.Count, e.Inventory.Lwfs.Count, e.Inventory.Adapters.Count, e.Inventory.Unavailable),
            exit, e.Ai, e.Trace, CurrentVersion, Processes: e.Processes, Remote: e.Remote);
}
