using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Tracewright.Core.Trace;

namespace Tracewright.Windows;

/// <summary>Reads DPC/ISR timings and the kernel module map from a WPR ETL (TraceEvent, MIT).</summary>
public static class EtlDpcIsrReader
{
    private const ulong KernelSpace = 0xFFFF_8000_0000_0000;

    public static DpcIsrDigest Read(string etlPath)
    {
        var events = new List<DpcIsrEvent>();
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
            source.Process();
            windowSeconds = (source.SessionEndTime - source.SessionStartTime).TotalSeconds;
            cpus = source.NumberOfProcessors;
        }
        return DpcIsrAggregator.Aggregate(events, modules.Values, windowSeconds, cpus);
    }
}
