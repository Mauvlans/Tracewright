using System.Runtime.InteropServices;
using Tracewright.Core.Collectors;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;

namespace Tracewright.Windows;

/// <summary>PDH sampler using English counter paths so localized Windows works.</summary>
public sealed class PdhCounterSampler : ICounterSampler
{
    private const uint PDH_FMT_DOUBLE = 0x00000200, PDH_FMT_NOCAP100 = 0x00008000;
    private const uint PDH_MORE_DATA = 0x800007D2, PDH_CSTATUS_VALID_DATA = 0, PDH_CSTATUS_NEW_DATA = 1;

    public async Task<IReadOnlyList<CounterSeries>> SampleAsync(IReadOnlyList<CounterSpec> specs, TimeSpan duration,
        TimeSpan interval, IProgress<SampleTick>? progress, CancellationToken ct)
    {
        Check(PdhOpenQueryW(null, IntPtr.Zero, out var query), "PdhOpenQuery");
        try
        {
            var counters = new List<(string Path, IntPtr Handle)>();
            foreach (var s in specs)
            {
                // Missing counter sets (e.g. TCPv4 on a stripped image) are skipped, not fatal.
                if (PdhAddEnglishCounterW(query, s.Path, IntPtr.Zero, out var h) == 0) counters.Add((s.Path, h));
            }
            if (counters.Count == 0) throw new Tracewright.Core.Engine.CaptureFailedException("No requested performance counters exist on this machine.");

            PdhCollectQueryData(query); // prime: rate counters need two collections
            var values = new Dictionary<(string, string), List<double>>();
            var clock = System.Diagnostics.Stopwatch.StartNew(); // monotonic: wall-clock changes must not skew sampling
            while (clock.Elapsed < duration)
            {
                await Task.Delay(interval, ct);
                if (PdhCollectQueryData(query) != 0) continue;
                var now = DateTimeOffset.UtcNow;
                foreach (var (path, handle) in counters)
                    foreach (var (instance, value) in Read(handle))
                    {
                        var key = (path, instance);
                        if (!values.TryGetValue(key, out var list)) values[key] = list = [];
                        list.Add(value);
                        progress?.Report(new SampleTick(path, instance, value, now));
                    }
            }
            return values.Where(kv => kv.Value.Any(double.IsFinite))
                .Select(kv => SeriesAggregator.Aggregate(kv.Key.Item1, kv.Key.Item2, kv.Value)).ToArray();
        }
        finally { PdhCloseQuery(query); }
    }

    private static unsafe IEnumerable<(string Instance, double Value)> Read(IntPtr counter)
    {
        // Instances can appear between the size query and the fill (adapter hot-add); retry with a bigger buffer.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            uint size = 0, count = 0;
            var status = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, ref count, IntPtr.Zero);
            if (status != PDH_MORE_DATA || size == 0) return [];
            size += 4096;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                status = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, ref count, buffer);
                if (status == PDH_MORE_DATA) continue;
                if (status != 0) return [];
                var result = new List<(string, double)>((int)count);
                var items = (PDH_FMT_COUNTERVALUE_ITEM_W*)buffer;
                for (var i = 0; i < count; i++)
                {
                    var it = items[i];
                    if (it.Value.CStatus is not (PDH_CSTATUS_VALID_DATA or PDH_CSTATUS_NEW_DATA)) continue;
                    result.Add((Marshal.PtrToStringUni(it.szName) ?? "", it.Value.doubleValue));
                }
                return result;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return [];
    }

    private static void Check(uint status, string api)
    {
        if (status != 0) throw new InvalidOperationException($"{api} failed: 0x{status:X8}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE { public uint CStatus; public double doubleValue; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM_W { public IntPtr szName; public PDH_FMT_COUNTERVALUE Value; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, ref uint count, IntPtr buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
}
