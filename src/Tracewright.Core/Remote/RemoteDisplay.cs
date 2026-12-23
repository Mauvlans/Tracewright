namespace Tracewright.Core.Remote;

/// <summary>One second of one remote session's RemoteFX/RDP counters (instance "RDP-Tcp 0").</summary>
public record RemoteSample(double FrameQuality, double InputFps, double OutputFps, double SkippedNetwork, double SkippedServer,
    double SkippedClient, double EncodeMs, double TcpRttMs, double UdpRttMs, double TcpBandwidthKbps, double UdpBandwidthKbps,
    double InputDelayMs);

/// <summary>A session's numbers over the window, taken only from seconds when the screen was changing ("active": RemoteFX
/// drew at least <see cref="RemoteDisplayMath.ActiveInputFps"/> frames). Idle seconds report quality 100 and RTT 0 (measured on the lab VM) and would hide a problem.</summary>
/// <param name="ActiveSeconds">Seconds with at least one input frame.</param>
/// <param name="FrameQuality">Average output quality vs source while active, % (100 = lossless).</param>
/// <param name="RttMs">Median round trip of the transport in use, from non-zero samples.</param>
/// <param name="BandwidthKbps">Median estimated bandwidth of the transport in use, from non-zero samples.</param>
/// <param name="Udp">True when the session used UDP (RDP Shortpath / UDP transport) at any point; false = TCP only.</param>
/// <param name="InputDelayP95Ms">95th percentile of "User Input Delay per Session" for the session (null if not available).</param>
public record RemoteSessionStats(string Instance, int Samples, int ActiveSeconds, double FrameQuality, double MinFrameQuality,
    double InputFps, double OutputFps, double SkippedNetwork, double SkippedServer, double SkippedClient, double EncodeMs,
    double EncodeP95Ms, double RttMs, double BandwidthKbps, bool Udp, double? InputDelayP95Ms);

/// <param name="InRemoteSession">Tracewright itself runs inside a remote session (GetSystemMetrics SM_REMOTESESSION).</param>
/// <param name="OwnInstance">RemoteFX instance of Tracewright's own session, when it runs in one.</param>
public record RemoteDisplaySnapshot(bool InRemoteSession, string? OwnInstance, double WindowSeconds,
    IReadOnlyList<RemoteSessionStats> Sessions, string? Unavailable = null)
{
    /// <summary>The session the verdict is about: Tracewright's own, else the busiest (most active seconds).</summary>
    public RemoteSessionStats? Primary => Sessions.FirstOrDefault(s => OwnInstance is not null && s.Instance.Equals(OwnInstance, StringComparison.OrdinalIgnoreCase))
        ?? Sessions.OrderByDescending(s => s.ActiveSeconds).ThenBy(s => s.Instance, StringComparer.Ordinal).FirstOrDefault();
}

public interface IRemoteDisplayCollector
{
    Task<RemoteDisplaySnapshot> CollectAsync(TimeSpan window, CancellationToken ct);
}

public static class RemoteDisplayMath
{
    /// <summary>Seconds with at least this many drawn frames count as "in use". Lab: Tracewright's own window (progress
    /// bar, sparkline) drew ~5 frames/s on an otherwise idle session, which at 1 frame/s made every second "active" and a
    /// throttled link look healthy (small updates fit through). Scrolling, video and window switching draw 20–40.</summary>
    public const double ActiveInputFps = 10;

    public static RemoteSessionStats Aggregate(string instance, IReadOnlyList<RemoteSample> samples)
    {
        var active = samples.Where(s => s.InputFps >= ActiveInputFps).ToArray();
        var udp = samples.Any(s => s.UdpBandwidthKbps > 0 || s.UdpRttMs > 0);
        double Avg(Func<RemoteSample, double> f) => active.Length == 0 ? 0 : Math.Round(active.Average(f), 2);
        var rtt = Median(samples.Select(s => udp ? s.UdpRttMs : s.TcpRttMs).Where(v => v > 0));
        var bw = Median(samples.Select(s => udp ? s.UdpBandwidthKbps : s.TcpBandwidthKbps).Where(v => v > 0));
        var delays = samples.Select(s => s.InputDelayMs).Where(v => v >= 0).ToArray();
        return new RemoteSessionStats(instance, samples.Count, active.Length,
            active.Length == 0 ? 100 : Avg(s => s.FrameQuality), active.Length == 0 ? 100 : active.Min(s => s.FrameQuality),
            Avg(s => s.InputFps), Avg(s => s.OutputFps), Avg(s => s.SkippedNetwork), Avg(s => s.SkippedServer), Avg(s => s.SkippedClient),
            Avg(s => s.EncodeMs), Percentile(active.Select(s => s.EncodeMs), 95), Math.Round(rtt, 1), Math.Round(bw, 0), udp,
            delays.Length == 0 ? null : Percentile(delays, 95));
    }

    /// <summary>WinStation name of an RDP session → lower-case RemoteFX instance name ("RDP-SxS260828700#0" →
    /// "rdp-sxs260828700 0"). Null for the console and services sessions.</summary>
    public static string? InstanceForWinStation(string station)
    {
        var hash = station.LastIndexOf('#');
        if (!station.StartsWith("RDP-", StringComparison.OrdinalIgnoreCase) || hash <= 4 || hash == station.Length - 1) return null;
        return (station[..hash] + " " + station[(hash + 1)..]).ToLowerInvariant();
    }

    private static double Median(IEnumerable<double> v) => Percentile(v, 50);

    private static double Percentile(IEnumerable<double> values, double p)
    {
        var a = values.Order().ToArray();
        if (a.Length == 0) return 0;
        var rank = (int)Math.Ceiling(p / 100 * a.Length) - 1;
        return Math.Round(a[Math.Clamp(rank, 0, a.Length - 1)], 2);
    }
}
