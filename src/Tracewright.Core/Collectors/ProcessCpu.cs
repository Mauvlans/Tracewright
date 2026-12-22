namespace Tracewright.Core.Collectors;

/// <param name="CpuPercent">Average share of the whole machine over the window (all logical CPUs = 100%).</param>
/// <param name="Cores">The same time expressed as CPU cores kept busy (1.0 = one core flat out).</param>
/// <param name="Services">Windows services hosted in this process (svchost.exe is meaningless without them).</param>
/// <param name="KnownAs">Plain-words identity from content/idle-catalog.yaml (null = not catalogued).</param>
/// <param name="Kind">Catalog kind: maintenance (finishes on its own), security, sync, memory, other.</param>
public record ProcessCpu(string Name, int Pid, double CpuPercent, double Cores, IReadOnlyList<string> Services,
    string? Company = null, string? Description = null, string? KnownAs = null, string? Kind = null, string? Advice = null);

/// <param name="TotalCpuPercent">All processes except Tracewright's own tools, % of the whole machine.</param>
/// <param name="ExcludedCpuPercent">Tracewright itself plus the trace tools it runs (wpr, pktmon, netsh, llama-server).</param>
/// <param name="UserActiveSeconds">Seconds in the window with keyboard/mouse input (GetLastInputInfo). Null when not in an
/// interactive session (e.g. run as a service), where it cannot be measured.</param>
public record ProcessCpuSnapshot(double WindowSeconds, int LogicalCpus, double TotalCpuPercent, double ExcludedCpuPercent,
    IReadOnlyList<ProcessCpu> Top, int? UserActiveSeconds = null, string? Unavailable = null)
{
    public const int MaxTop = 15;
}

public interface IProcessCpuCollector
{
    Task<ProcessCpuSnapshot> CollectAsync(TimeSpan window, CancellationToken ct);
}

public static class ProcessCpuMath
{
    /// <summary>Turns two CPU-time snapshots into per-process averages. Processes present only at the end are counted from
    /// zero (they started in the window); processes that exited are lost, which only under-reports.</summary>
    public static ProcessCpuSnapshot Build(IReadOnlyDictionary<int, (string Name, TimeSpan Cpu)> start,
        IReadOnlyDictionary<int, (string Name, TimeSpan Cpu)> end, TimeSpan window, int logicalCpus,
        Func<int, string, bool> excluded, Func<int, IReadOnlyList<string>> services,
        Func<int, (string? Company, string? Description)>? describe = null, int? userActiveSeconds = null)
    {
        var capacity = window.TotalSeconds * Math.Max(1, logicalCpus);
        double total = 0, excl = 0;
        var rows = new List<(int Pid, string Name, double Sec)>();
        foreach (var (pid, e) in end)
        {
            if (pid == 0) continue; // System Idle Process
            var before = start.TryGetValue(pid, out var s) && s.Name.Equals(e.Name, StringComparison.OrdinalIgnoreCase) ? s.Cpu : TimeSpan.Zero;
            var sec = Math.Max(0, (e.Cpu - before).TotalSeconds);
            if (excluded(pid, e.Name)) { excl += sec; continue; }
            total += sec;
            if (sec > 0) rows.Add((pid, e.Name, sec));
        }
        var top = rows.OrderByDescending(r => r.Sec).ThenBy(r => r.Pid).Take(ProcessCpuSnapshot.MaxTop).Select(r =>
        {
            var (company, description) = describe?.Invoke(r.Pid) ?? (null, null);
            return new ProcessCpu(r.Name, r.Pid, Math.Round(100 * r.Sec / capacity, 2), Math.Round(r.Sec / window.TotalSeconds, 3),
                services(r.Pid), company, description);
        }).ToArray();
        return new ProcessCpuSnapshot(Math.Round(window.TotalSeconds, 1), logicalCpus, Math.Round(100 * total / capacity, 2),
            Math.Round(100 * excl / capacity, 2), top, userActiveSeconds);
    }

    public static readonly string[] OwnTools = ["tw", "tracewright", "wpr", "pktmon", "netsh", "llama-server"];
}
