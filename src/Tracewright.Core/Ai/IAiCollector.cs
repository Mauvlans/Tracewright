namespace Tracewright.Core.Ai;

public interface IAiCollector
{
    /// <summary>Finds AI workloads and measures their CPU/RAM/GPU-NPU over <paramref name="window"/>. Never throws for
    /// collection problems: returns a snapshot with <see cref="AiSnapshot.Unavailable"/> set instead.</summary>
    Task<AiSnapshot> CollectAsync(TimeSpan window, CancellationToken ct);
}
