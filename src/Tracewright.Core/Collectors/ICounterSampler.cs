using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;

namespace Tracewright.Core.Collectors;

public record SampleTick(string Name, string Instance, double Value, DateTimeOffset At);

public interface ICounterSampler
{
    /// <summary>Samples every spec (wildcards expanded) at <paramref name="interval"/> for <paramref name="duration"/>.
    /// Implementations prime rate counters before the first recorded sample, so every recorded value is valid.</summary>
    Task<IReadOnlyList<CounterSeries>> SampleAsync(IReadOnlyList<CounterSpec> specs, TimeSpan duration, TimeSpan interval,
        IProgress<SampleTick>? progress, CancellationToken ct);
}

public interface IUptimeProvider
{
    TimeSpan Uptime { get; }
}
