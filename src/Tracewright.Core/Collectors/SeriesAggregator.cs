using Tracewright.Core.Model;

namespace Tracewright.Core.Collectors;

public static class SeriesAggregator
{
    public static CounterSeries Aggregate(string name, string instance, IReadOnlyList<double> values)
    {
        var v = values.Where(double.IsFinite).OrderBy(x => x).ToArray();
        if (v.Length == 0) throw new ArgumentException("At least one finite sample is required.", nameof(values));
        // Nearest-rank percentile: rank = ceil(p * n), 1-based.
        var p95 = v[(int)Math.Ceiling(0.95 * v.Length) - 1];
        return new CounterSeries(name, instance, v.Average(), p95, v[^1], v.Length);
    }
}
