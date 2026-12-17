namespace Tracewright.Core.Trace;

public interface ITraceCollector
{
    /// <summary>Records a kernel/packet trace for <paramref name="window"/> and digests it. Raw files are deleted unless
    /// <paramref name="keepRawIn"/> is set (then they are moved there). Never throws for capture problems: returns a digest
    /// whose missing parts are explained in <see cref="TraceDigest.Notes"/>.</summary>
    Task<TraceDigest> CaptureAsync(TimeSpan window, string? keepRawIn, CancellationToken ct);
}
