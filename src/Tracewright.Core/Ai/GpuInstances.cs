using System.Globalization;
using System.Text.RegularExpressions;
using Tracewright.Core.Model;

namespace Tracewright.Core.Ai;

/// <summary>Per-process GPU/NPU usage from the same counters Task Manager uses. NPUs (MCDM devices) appear here too.</summary>
public static partial class GpuInstances
{
    public const string EngineCounter = @"\GPU Engine(*)\Utilization Percentage";
    public const string DedicatedMemoryCounter = @"\GPU Process Memory(*)\Dedicated Usage";

    [GeneratedRegex(@"^pid_(\d+)_luid_(0x[0-9A-Fa-f]+_0x[0-9A-Fa-f]+)_phys_\d+(?:_eng_\d+_engtype_(.+))?$")]
    private static partial Regex InstanceRegex();

    public static (int Pid, string Luid, string EngineType)? ParseEngine(string instance)
    {
        var m = InstanceRegex().Match(instance);
        return m.Success ? (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value, m.Groups[3].Value) : null;
    }

    /// <summary>Task Manager semantics: within an engine type, sum the engines; per process, take the busiest type.</summary>
    public static IReadOnlyDictionary<int, (double AcceleratorPercent, double DedicatedBytes)> PerProcess(IEnumerable<CounterSeries> series)
    {
        var list = series.ToArray();
        var util = list.Where(s => s.Name == EngineCounter).Select(s => (P: ParseEngine(s.Instance), s.Avg)).Where(x => x.P is not null)
            .GroupBy(x => (x.P!.Value.Pid, x.P.Value.Luid, x.P.Value.EngineType)).Select(g => (g.Key.Pid, Sum: g.Sum(x => x.Avg)))
            .GroupBy(x => x.Pid).ToDictionary(g => g.Key, g => Math.Min(100, g.Max(x => x.Sum)));
        var mem = list.Where(s => s.Name == DedicatedMemoryCounter).Select(s => (P: ParseEngine(s.Instance), s.Max)).Where(x => x.P is not null)
            .GroupBy(x => x.P!.Value.Pid).ToDictionary(g => g.Key, g => g.Sum(x => x.Max));
        return util.Keys.Union(mem.Keys).ToDictionary(pid => pid, pid => (util.GetValueOrDefault(pid), mem.GetValueOrDefault(pid)));
    }
}
