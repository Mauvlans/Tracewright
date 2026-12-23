namespace Tracewright.Core.Model;

public record CounterSeries(string Name, string Instance, double Avg, double P95, double Max, int Samples);

public record Evidence(string SchemaVersion, DateTimeOffset CollectedAt, TimeSpan Uptime, bool PreGate,
    IReadOnlyList<CounterSeries> Counters, InventorySnapshot Inventory, IReadOnlyList<string>? Gaps = null,
    Tracewright.Core.Ai.AiSnapshot? Ai = null, Tracewright.Core.Trace.TraceDigest? Trace = null,
    Tracewright.Core.Collectors.ProcessCpuSnapshot? Processes = null, Tracewright.Core.Remote.RemoteDisplaySnapshot? Remote = null)
{
    public CounterSeries? Get(string name, string? instance = null) =>
        Counters.FirstOrDefault(c => c.Name == name && (instance is null || c.Instance == instance));
}
