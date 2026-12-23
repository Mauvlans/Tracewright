using Tracewright.Core.Model;
using Tracewright.Core.Remote;

namespace Tracewright.Core.Rules;

/// <summary>Shared gate: a remote session that was actually drawing something long enough to judge.</summary>
internal static class RemoteGate
{
    public static RemoteSessionStats? Active(Evidence e, RuleThresholds t) =>
        e.Remote is { Unavailable: null } r && r.Primary is { } s && s.ActiveSeconds >= t.Rdp.MinActiveSeconds ? s : null;

    public static string Src(RemoteSessionStats s) => $"RemoteFX counters · {s.Instance} · {s.ActiveSeconds} s with screen changes";
    public static string Transport(RemoteSessionStats s) => s.Udp ? "UDP" : "TCP only";
}

/// <summary>RDP-001: the connection can't carry the session: RemoteFX skips frames for lack of "network resources" and lowers
/// picture quality (pixelation). Lab VM, 4 Mbit/s + 80 ms + 1% loss: quality 60%, ~34 frames/s skipped, 1.5 frames/s sent.
/// Caveat proven in the lab: a connecting device starved of CPU (FreeRDP at 5% of a core, gigabit LAN) produced the same
/// picture — 36 frames/s skipped for "network", 0 for "client" — because over TCP a client that stops reading looks like a
/// slow network from inside the session. Hence "connection", and the advice to compare from another device/network.</summary>
public sealed class Rdp001NetworkBottleneck : IRule
{
    public string Id => "RDP-001";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        if (RemoteGate.Active(e, t) is not { } s) return null;
        var skipping = s.SkippedNetwork >= t.Rdp.SkippedFramesPerSec && s.SkippedNetwork >= s.SkippedServer && s.SkippedNetwork >= s.SkippedClient;
        var blurry = s.FrameQuality < t.Rdp.FrameQualityPercent && s.SkippedNetwork > 0;
        if (!skipping && !blurry) return null;
        var src = RemoteGate.Src(s);
        return new Finding(Id,
            $"The connection can't keep up with the remote session: picture quality {s.FrameQuality:0}%, {s.SkippedNetwork:0.#} frames/s dropped " +
            $"({RemoteGate.Transport(s)}, round trip {s.RttMs:0} ms, about {s.BandwidthKbps / 1000:0.#} Mbit/s)",
            FindingKind.Cause, 4,
            [
                new("Frames skipped per second: not enough network", s.SkippedNetwork, t.Rdp.SkippedFramesPerSec, src),
                new("Picture quality while the screen changes (%)", s.FrameQuality, t.Rdp.FrameQualityPercent, src),
                new("Frames sent per second (threshold = frames the remote PC drew)", s.OutputFps, s.InputFps, src),
                new($"Round trip ({RemoteGate.Transport(s)}, ms)", s.RttMs, t.Rdp.RttMs, src),
            ], s.Instance);
    }
}

/// <summary>RDP-002: the session runs over TCP only (no UDP / RDP Shortpath) while it struggles. TCP slows down hard on
/// loss and latency, which is when pixelation and lag show up. Contributing: it makes a network problem worse.</summary>
public sealed class Rdp002TcpOnly : IRule
{
    public string Id => "RDP-002";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        if (RemoteGate.Active(e, t) is not { } s || s.Udp) return null;
        var struggling = s.SkippedNetwork >= t.Rdp.SkippedFramesPerSec || s.RttMs >= t.Rdp.RttMs ||
                         (s.FrameQuality < t.Rdp.FrameQualityPercent && s.SkippedNetwork > 0);
        if (!struggling) return null;
        return new Finding(Id, "The remote session is using TCP only, not UDP, which makes it more sensitive to delay and packet loss",
            FindingKind.Contributing, 3,
            [new("UDP transport in use (1 = yes)", 0, 1, RemoteGate.Src(s)), new("Round trip (TCP, ms)", s.RttMs, t.Rdp.RttMs, RemoteGate.Src(s))],
            s.Instance);
    }
}

/// <summary>RDP-003: the remote PC itself can't keep up: frames skipped for server resources, slow encoding (Microsoft:
/// above 33 ms per frame causes lag) or long input delay (clicks wait in the queue). Names the busiest process when one
/// stands out.</summary>
public sealed class Rdp003HostBusy : IRule
{
    public string Id => "RDP-003";
    public static readonly IReadOnlySet<string> Pipeline = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "dwm.exe", "csrss.exe", "rdpclip.exe", "rdpinput.exe", "rdpshell.exe", "TextInputHost.exe" };
    public static readonly IReadOnlySet<string> PipelineServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "TermService", "UmRdpService", "SessionEnv", "RDAgentBootLoader", "RdAgent" };

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        if (e.Remote is not { Unavailable: null } r || r.Primary is not { } s) return null;
        var active = s.ActiveSeconds >= t.Rdp.MinActiveSeconds;
        var items = new List<EvidenceItem>();
        var src = RemoteGate.Src(s);
        if (active && s.SkippedServer >= t.Rdp.SkippedFramesPerSec) items.Add(new("Frames skipped per second: remote PC too busy", s.SkippedServer, t.Rdp.SkippedFramesPerSec, src));
        if (active && s.EncodeMs >= t.Rdp.EncodeMs) items.Add(new("Average time to encode a frame (ms)", s.EncodeMs, t.Rdp.EncodeMs, src));
        // Input delay is measured whenever someone clicks or types, even on a still screen.
        if (s.InputDelayP95Ms is { } d && d >= t.Rdp.InputDelayMs) items.Add(new("Input delay, 95th percentile (ms)", d, t.Rdp.InputDelayMs, "User Input Delay per Session"));
        // Lab VM at 98% CPU: the encoder kept up (23 of 24 frames/s), so the frame counters alone said "fine" while every
        // app in the session was starved. A saturated remote PC is a finding on its own while the session is in use.
        var saturated = active && e.Processes is { Unavailable: null } pc && pc.TotalCpuPercent >= t.Rdp.HostCpuPercent;
        if (items.Count == 0 && !saturated) return null;
        // Never blame the remote-display pipeline itself: on the lab VM the busiest process under load was svchost hosting
        // TermService (the RDP service encoding the screen), a victim of the load, not its cause.
        // Same-name processes add up (lab: 8 PowerShell jobs at ~0.74 cores each); svchost stays split by service.
        var groups = (e.Processes?.Top ?? [])
            .Where(p => !Idle001BusyProcess.KernelProcesses.Contains(p.Name) && !Pipeline.Contains(p.Name) && !p.Services.Any(s => PipelineServices.Contains(s)))
            .GroupBy(p => p.Name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) ? p.Name + "|" + string.Join(",", p.Services) : p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (First: g.First(), Count: g.Count(), Cores: Math.Round(g.Sum(p => p.Cores), 2)))
            .OrderByDescending(g => g.Cores).ToArray();
        var top = groups.FirstOrDefault(g => g.Cores >= t.Idle001.ProcessCores);
        var busy = top.First;
        var who = busy is null ? null : top.Count > 1 ? $"{top.Count} copies of {Idle001BusyProcess.Label(busy)}" : Idle001BusyProcess.Label(busy);
        if (busy is not null) items.Add(new($"CPU used by {busy.Name}{(top.Count > 1 ? $" ({top.Count} processes)" : "")} (cores)", top.Cores, t.Idle001.ProcessCores, "Process CPU time"));
        if (e.Processes is { Unavailable: null } ps) items.Add(new("Whole remote PC CPU busy (%)", ps.TotalCpuPercent, t.Rdp.HostCpuPercent, "Process CPU time"));
        return new Finding(Id, "The remote PC is too busy to keep the screen and clicks responsive" +
            (busy is null ? "" : $": {who} {(top.Count > 1 ? "are" : "is")} using {top.Cores:0.##} {(top.Cores >= 1.5 ? "cores" : "of a core")}"),
            FindingKind.Cause, busy is null ? 3 : 4, items, busy?.Name);
    }
}

/// <summary>RDP-004: the device the user connects from can't decode/draw fast enough (old thin client, many or 4K
/// monitors, software decoding).</summary>
public sealed class Rdp004ClientBusy : IRule
{
    public string Id => "RDP-004";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        if (RemoteGate.Active(e, t) is not { } s || s.SkippedClient < t.Rdp.SkippedFramesPerSec || s.SkippedClient < s.SkippedNetwork) return null;
        return new Finding(Id, $"The device you connect from can't keep up: {s.SkippedClient:0.#} frames/s dropped because it could not draw them",
            FindingKind.Cause, 4, [new("Frames skipped per second: connecting device too slow", s.SkippedClient, t.Rdp.SkippedFramesPerSec, RemoteGate.Src(s))],
            s.Instance);
    }
}

/// <summary>RDP-005: long round trip on its own: every click waits for the trip to the remote PC and back.</summary>
public sealed class Rdp005Latency : IRule
{
    public string Id => "RDP-005";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        // Same activity gate as quality: a handful of round-trip samples from a mostly idle session is not a measurement.
        if (RemoteGate.Active(e, t) is not { } s || s.RttMs < t.Rdp.RttMs) return null;
        return new Finding(Id, $"Every click waits {s.RttMs:0} ms for the round trip to the remote PC",
            FindingKind.Contributing, 3, [new($"Round trip ({RemoteGate.Transport(s)}, ms)", s.RttMs, t.Rdp.RttMs, RemoteGate.Src(s))], s.Instance);
    }
}
