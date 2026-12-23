using System.Runtime.InteropServices;
using Tracewright.Core.Collectors;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Remote;

namespace Tracewright.Windows;

/// <summary>RemoteFX Graphics / RemoteFX Network / User Input Delay per Session, sampled every second through the same
/// English-path PDH sampler as the baseline. Instances: graphics "RDP-Tcp 0", network "RDP-tcp 0" (case differs), input
/// delay by session id. WinStation "RDP-Tcp#0" ↔ instance "RDP-Tcp 0"; Windows 365 / AVD: "RDP-SxS260828700#0" ↔
/// "rdp-sxs260828700 0" (first W365 field run: only RDP-Tcp was mapped, so input delay and the own session were lost).</summary>
public sealed class WindowsRemoteDisplayCollector : IRemoteDisplayCollector
{
    private const string G = @"\RemoteFX Graphics(*)\", N = @"\RemoteFX Network(*)\";
    private static readonly string[] Paths =
    [
        G + "Frame Quality", G + "Input Frames/Second", G + "Output Frames/Second", G + "Average Encoding Time",
        G + "Frames Skipped/Second - Insufficient Network Resources", G + "Frames Skipped/Second - Insufficient Server Resources",
        G + "Frames Skipped/Second - Insufficient Client Resources",
        N + "Current TCP RTT", N + "Current UDP RTT", N + "Current TCP Bandwidth", N + "Current UDP Bandwidth",
        @"\User Input Delay per Session(*)\Max Input Delay",
    ];

    public async Task<RemoteDisplaySnapshot> CollectAsync(TimeSpan window, CancellationToken ct)
    {
        var remote = GetSystemMetrics(0x1000 /* SM_REMOTESESSION */) != 0;
        string? own = null;
        Dictionary<string, string> sessionIdByInstance = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (id, station) in Sessions())
                if (RemoteDisplayMath.InstanceForWinStation(station) is { } inst)
                {
                    sessionIdByInstance[inst] = id.ToString();
                    if (id == System.Diagnostics.Process.GetCurrentProcess().SessionId) own = inst;
                }
        }
        catch { /* names only */ }

        var ticks = new List<SampleTick>();
        try
        {
            await new PdhCounterSampler().SampleAsync(Paths.Select(p => new CounterSpec(p, "session")).ToArray(), window,
                TimeSpan.FromSeconds(1), new SyncProgress(t => { lock (ticks) ticks.Add(t); }), ct);
        }
        catch (Tracewright.Core.Engine.CaptureFailedException)
        {
            return new RemoteDisplaySnapshot(remote, own, window.TotalSeconds, []); // no RemoteFX counters: no remote sessions here
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RemoteDisplaySnapshot(remote, own, window.TotalSeconds, [], ex.Message);
        }

        var delayBySession = ticks.Where(t => t.Name.EndsWith("Max Input Delay")).GroupBy(t => (t.Instance, t.At)).ToDictionary(g => g.Key, g => g.First().Value);
        var sessions = ticks.Where(t => t.Name.StartsWith(G) || t.Name.StartsWith(N))
            .GroupBy(t => t.Instance.ToLowerInvariant())
            .Select(inst =>
            {
                var samples = inst.GroupBy(t => t.At).OrderBy(g => g.Key).Select(g =>
                {
                    double V(string suffix) => g.FirstOrDefault(t => t.Name.EndsWith(suffix, StringComparison.Ordinal))?.Value ?? 0;
                    var delay = sessionIdByInstance.TryGetValue(inst.Key, out var sid) && delayBySession.TryGetValue((sid, g.Key), out var d) ? d : -1;
                    return new RemoteSample(V("Frame Quality"), V("Input Frames/Second"), V("Output Frames/Second"),
                        V("Insufficient Network Resources"), V("Insufficient Server Resources"), V("Insufficient Client Resources"),
                        V("Average Encoding Time"), V("Current TCP RTT"), V("Current UDP RTT"), V("Current TCP Bandwidth"),
                        V("Current UDP Bandwidth"), delay);
                }).ToArray();
                return RemoteDisplayMath.Aggregate(DisplayName(inst.Key), samples);
            })
            .Where(s => s.Samples > 0).ToArray();
        return new RemoteDisplaySnapshot(remote, own is null ? null : DisplayName(own), window.TotalSeconds, sessions);
    }

    private static string DisplayName(string lower) => lower.StartsWith("rdp-tcp ", StringComparison.Ordinal) ? "RDP-Tcp " + lower[8..]
        : lower.StartsWith("rdp-sxs", StringComparison.Ordinal) ? "RDP-SxS" + lower[7..] : lower;

    private sealed class SyncProgress(Action<SampleTick> a) : IProgress<SampleTick> { public void Report(SampleTick v) => a(v); }

    private static IEnumerable<(int Id, string Station)> Sessions()
    {
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buf, out var count)) yield break;
        try
        {
            var size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var s = Marshal.PtrToStructure<WTS_SESSION_INFO>(buf + i * size);
                yield return (s.SessionId, s.pWinStationName ?? "");
            }
        }
        finally { WTSFreeMemory(buf); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WTS_SESSION_INFO { public int SessionId; [MarshalAs(UnmanagedType.LPWStr)] public string? pWinStationName; public int State; }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr info, out int count);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr p);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
