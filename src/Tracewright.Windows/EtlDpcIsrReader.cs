using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Tracewright.Core.Trace;

namespace Tracewright.Windows;

/// <summary>Reads DPC/ISR timings and the kernel module map from a WPR ETL (TraceEvent, MIT).</summary>
public static class EtlDpcIsrReader
{
    private const ulong KernelSpace = 0xFFFF_8000_0000_0000;
    private const int SystemPid = 4;

    public static DpcIsrDigest Read(string etlPath) => ReadAll(etlPath).DpcIsr;

    /// <summary>DPC/ISR routine timings plus sampled-profile stacks inside DPC/ISR (stack frames only for those samples).</summary>
    public static (DpcIsrDigest DpcIsr, DpcStackDigest? Stacks, DpcStackDigest? SystemThreads) ReadAll(string etlPath)
    {
        var events = new List<DpcIsrEvent>();
        var samples = new List<ProfileSample>();
        var pending = new Dictionary<(long Qpc, int Thread), int>(); // DPC/ISR sample index awaiting its StackWalk event
        long sampleCount = 0;
        var intervalMs = 1.0; // Windows default; overwritten by the trace's own PerfInfoCollectionStart/SetInterval events
        var modules = new Dictionary<ulong, KernelModule>();
        double windowSeconds;
        int cpus;
        using (var source = new ETWTraceEventSource(etlPath))
        {
            var k = source.Kernel;
            void Image(ImageLoadTraceData d)
            {
                if (d.ImageBase >= KernelSpace && d.ImageSize > 0) modules[d.ImageBase] = new KernelModule(d.FileName, d.ImageBase, (ulong)d.ImageSize);
            }
            void Dpc(DPCTraceData d) =>
                events.Add(new DpcIsrEvent(DpcIsrKind.Dpc, d.ProcessorNumber, d.Routine, Math.Max(0, d.ElapsedTimeMSec * 1000)));
            k.ImageLoad += Image;
            k.ImageDCStart += Image;
            k.ImageDCStop += Image;
            k.PerfInfoDPC += Dpc;
            k.PerfInfoThreadedDPC += Dpc;
            k.PerfInfoTimerDPC += Dpc;
            k.PerfInfoISR += d =>
                events.Add(new DpcIsrEvent(DpcIsrKind.Isr, d.ProcessorNumber, d.Routine, Math.Max(0, d.ElapsedTimeMSec * 1000)));
            void Interval(SampledProfileIntervalTraceData d) { if (d.SampleSource == 0 && d.NewInterval > 0) intervalMs = d.NewInterval / 10_000.0; }
            k.PerfInfoCollectionStart += Interval;
            k.PerfInfoCollectionEnd += Interval;
            k.PerfInfoSetInterval += Interval;
            k.PerfInfoSample += d =>
            {
                sampleCount++;
                var inDpcIsr = d.ExecutingDPC || d.ExecutingISR;
                // Stacks are kept for DPC/ISR samples and for System (pid 4) threads: the two places driver code runs.
                var keep = inDpcIsr || d.ProcessID == SystemPid;
                samples.Add(new ProfileSample(d.ProcessorNumber, d.ExecutingDPC, d.ExecutingISR, keep ? [d.InstructionPointer] : [], d.ProcessID));
#pragma warning disable CS0618 // StackWalk events reference their sample by exact QPC; relative ms would not match
                if (keep) pending[(d.TimeStampQPC, d.ThreadID)] = samples.Count - 1;
#pragma warning restore CS0618
            };
            k.StackWalkStack += st =>
            {
                if (!pending.Remove((st.EventTimeStampQPC, st.ThreadID), out var i)) return;
                // Keep the sample's interrupted IP as frame 0 (where the CPU really was) in case the walked stack does not
                // start there; the aggregator counts each module once per sample, so a duplicate frame is harmless.
                var frames = new ulong[st.FrameCount + 1];
                frames[0] = samples[i].Frames[0];
                for (var f = 0; f < st.FrameCount; f++) frames[f + 1] = st.InstructionPointer(f);
                samples[i] = samples[i] with { Frames = frames };
            };
            source.Process();
            windowSeconds = (source.SessionEndTime - source.SessionStartTime).TotalSeconds;
            cpus = source.NumberOfProcessors;
        }
        var dpc = DpcIsrAggregator.Aggregate(events, modules.Values, windowSeconds, cpus);
        var stacks = sampleCount == 0 ? null : DpcStackAggregator.Aggregate(samples, modules.Values, windowSeconds, intervalMs);
        var system = sampleCount == 0 ? null : DpcStackAggregator.Aggregate(samples, modules.Values, windowSeconds, intervalMs,
            s => s.Pid == SystemPid && !s.InDpc && !s.InIsr);
        return (dpc, stacks, system);
    }
}
