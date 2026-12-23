using Tracewright.Core.Collectors;
using Tracewright.Core.Fixes;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Presentation;
using Tracewright.Core.Reasoning;
using Tracewright.Core.Remote;
using Tracewright.Core.Rules;

namespace Tracewright.Core.Tests;

public class RemoteDisplayTests
{
    private static readonly RuleThresholds T = RuleThresholds.Load(TestFiles.Content("rules.yaml"));
    private static readonly Playbook P = PlaybookLoader.Load(TestFiles.Content("playbooks", "screen-slow.yaml"));

    // Shapes measured on the lab VM (Edge drawing full-screen noise over RDP, TCP only).
    private static RemoteSample Clean() => new(80, 31.6, 31.6, 0, 0, 0, 25, 12, 0, 130_000, 0, 0);
    private static RemoteSample Throttled() => new(60, 33, 1.5, 32, 0, 0, 13, 150, 0, 1_950, 0, 0);
    private static RemoteSample Idle() => new(100, 0, 0, 0, 0, 0, 1, 0, 0, 3_300, 0, 0);

    private static Evidence Ev(RemoteSessionStats? s, ProcessCpuSnapshot? p = null) =>
        new("2", DateTimeOffset.Now, TimeSpan.FromHours(5), false, [], new InventorySnapshot([], [], [], [], new Dictionary<string, string>()),
            [], null, null, p, s is null ? new RemoteDisplaySnapshot(false, null, 120, []) : new RemoteDisplaySnapshot(true, s.Instance, 120, [s]));

    private static RemoteSessionStats Stats(params RemoteSample[] s) => RemoteDisplayMath.Aggregate("RDP-Tcp 0", s);
    private static RemoteSample[] Repeat(Func<RemoteSample> f, int n) => Enumerable.Range(0, n).Select(_ => f()).ToArray();

    [Fact]
    public void Aggregate_UsesOnlySecondsWithScreenChanges_RttFromNonZero_TcpOnly()
    {
        var s = Stats([.. Repeat(Throttled, 20), .. Repeat(Idle, 100)]);
        Assert.Equal(20, s.ActiveSeconds);
        Assert.Equal(60, s.FrameQuality);          // idle seconds (quality 100) don't dilute it
        Assert.Equal(32, s.SkippedNetwork);
        Assert.Equal(150, s.RttMs);                // idle RTT 0 ignored
        Assert.False(s.Udp);
        Assert.Null(s.InputDelayP95Ms is > 0 ? s.InputDelayP95Ms : null);
    }

    [Fact] // lab: Tracewright's own window drew ~5 frames/s on an idle session; that is not someone using it
    public void OwnProgressRedraws_DoNotCountAsActive()
    {
        var s = Stats(Repeat(() => Idle() with { InputFps = 5, OutputFps = 2 }, 60));
        Assert.Equal(0, s.ActiveSeconds);
    }

    [Fact]
    public void Throttled_Rdp001Cause_Rdp002TcpContributing_NoHostOrClientBlame()
    {
        var fs = RuleCatalog.CreateEngine().Run(Ev(Stats(Repeat(Throttled, 60))), P, T);
        var net = fs.Single(f => f.RuleId == "RDP-001");
        Assert.Equal(FindingKind.Cause, net.Kind);
        Assert.StartsWith("The connection can't keep up with the remote session: picture quality 60%, 32 frames/s dropped (TCP only, round trip 150 ms", net.Title);
        Assert.Equal(FindingKind.Contributing, fs.Single(f => f.RuleId == "RDP-002").Kind);
        Assert.Contains(fs, f => f.RuleId == "RDP-005"); // 150 ms ≥ threshold
        Assert.DoesNotContain(fs, f => f.RuleId is "RDP-003" or "RDP-004");
        Assert.All(fs, f => Assert.NotEqual($"Rule {f.RuleId} reported a problem", RuleExplanations.For(f).Headline));
        Assert.Contains(FixCatalog.Propose(Ev(null), fs), x => x.FixId == "remote:RDP-001" && x.Action is null);
    }

    [Fact]
    public void Clean_NoFindings_EvenWithNoiseQualityAround80()
    {
        Assert.Empty(RuleCatalog.CreateEngine().Run(Ev(Stats(Repeat(Clean, 60))), P, T));
    }

    [Fact]
    public void NoRemoteSession_OrTooFewActiveSeconds_NoFindings()
    {
        Assert.Empty(RuleCatalog.CreateEngine().Run(Ev(null), P, T));
        Assert.Empty(RuleCatalog.CreateEngine().Run(Ev(Stats([.. Repeat(Throttled, 5), .. Repeat(Idle, 100)])), P, T));
    }

    [Fact]
    public void Udp_NoTcpFinding()
    {
        var udp = Repeat(() => Throttled() with { UdpRttMs = 150, UdpBandwidthKbps = 2000 }, 60);
        var fs = RuleCatalog.CreateEngine().Run(Ev(Stats(udp)), P, T);
        Assert.Contains(fs, f => f.RuleId == "RDP-001" && f.Title.Contains("(UDP, round trip 150 ms"));
        Assert.DoesNotContain(fs, f => f.RuleId == "RDP-002");
    }

    [Fact]
    public void HostBusy_NamesBusiestProcess_InputDelay()
    {
        var busy = Repeat(() => Clean() with { SkippedServer = 12, EncodeMs = 48, InputDelayMs = 350 }, 60);
        var procs = new ProcessCpuSnapshot(120, 4, 60, 0.1, [new ProcessCpu("render.exe", 7, 50, 2.0, [])], 30);
        var f = RuleCatalog.CreateEngine().Run(Ev(Stats(busy), procs), P, T).Single(x => x.RuleId == "RDP-003");
        Assert.Equal("render.exe", f.Subject);
        Assert.EndsWith("render.exe is using 2 cores", f.Title);
        Assert.Contains(f.Evidence, x => x.Metric.StartsWith("Input delay") && x.Value == 350);
    }

    [Fact] // lab VM: 98% CPU but 23 of 24 frames/s sent; the frame counters alone missed it
    public void HostSaturated_EncoderKeepsUp_StillRdp003()
    {
        var procs = new ProcessCpuSnapshot(60, 8, 98.3, 0.1,
            [new ProcessCpu("svchost.exe", 8, 18, 1.47, ["TermService"]), new ProcessCpu("powershell.exe", 9, 9.25, 0.74, []),
             new ProcessCpu("powershell.exe", 10, 9.25, 0.74, []), new ProcessCpu("powershell.exe", 11, 9.25, 0.74, [])], 0);
        var f = RuleCatalog.CreateEngine().Run(Ev(Stats(Repeat(() => Clean() with { InputFps = 24, OutputFps = 22.6 }, 60)), procs), P, T).Single();
        Assert.Equal("RDP-003", f.RuleId);
        Assert.Equal("powershell.exe", f.Subject); // not the RDP service doing the encoding
        Assert.EndsWith("3 copies of powershell.exe are using 2.22 cores", f.Title);
        Assert.Contains(f.Evidence, x => x.Metric.StartsWith("Whole remote PC CPU") && x.Value == 98.3);
        Assert.Empty(RuleCatalog.CreateEngine().Run(Ev(Stats(Repeat(Clean, 60)), procs with { TotalCpuPercent = 40 }), P, T));
    }

    [Fact] // lab VM under load: CPU 0 at 3.6% DPC + 7.2% ISR from the session's own traffic
    public void UnnamedCpu001_IsContributing_WhenRemoteSessionIsTheCause()
    {
        var cpu0 = new[] { new CounterSeries(@"\Processor Information(*)\% DPC Time", "0,0", 3.62, 5, 6, 60), new CounterSeries(@"\Processor Information(*)\% Interrupt Time", "0,0", 7.18, 9, 10, 60) };
        var ev = Ev(Stats(Repeat(Throttled, 60))) with { Counters = cpu0 };
        var fs = RuleCatalog.CreateEngine().Run(ev, P, T);
        Assert.Equal(FindingKind.Contributing, fs.Single(f => f.RuleId == "CPU-001").Kind);
        Assert.Equal(FindingKind.Cause, RuleCatalog.CreateEngine().Run(Ev(null) with { Counters = cpu0 }, P, T).Single(f => f.RuleId == "CPU-001").Kind);
    }

    [Fact]
    public void ClientBusy_Rdp004()
    {
        var f = RuleCatalog.CreateEngine().Run(Ev(Stats(Repeat(() => Clean() with { SkippedClient = 9, OutputFps = 20 }, 60))), P, T);
        Assert.Equal(FindingKind.Cause, f.Single(x => x.RuleId == "RDP-004").Kind);
        Assert.DoesNotContain(f, x => x.RuleId == "RDP-001");
    }

    [Fact]
    public void Narration_RemoteNumbersAllowed_RuleIdsRejected()
    {
        var ev = Ev(Stats(Repeat(Throttled, 60)));
        var fs = RuleCatalog.CreateEngine().Run(ev, P, T);
        var rep = Report.ReportDocument.Create("r-1", new Engine.DiagnoseRequest("screen-slow", "quick"), P, ev, fs, 10, 15);
        var facts = NarrationFacts.From(rep);
        var ids = fs.Select(f => f.RuleId).ToArray();
        Assert.Empty(NarrationGuard.Check("The connection can't keep up: picture quality fell to 60% and only 1.5 of 33 frames per second got through, with a 150 ms round trip over TCP.", ids, facts));
        Assert.Contains(NarrationGuard.Check("RDP-001 fired because the network is slow and the picture quality is 60%.", ids, facts), p => p.Contains("RDP-001"));
    }

    [Theory] // first Windows 365 field run: instance "rdp-sxs260828700 0"
    [InlineData("RDP-Tcp#0", "rdp-tcp 0")]
    [InlineData("RDP-SxS260828700#0", "rdp-sxs260828700 0")]
    [InlineData("RDP-Tcp#12", "rdp-tcp 12")]
    [InlineData("Console", null)]
    [InlineData("Services", null)]
    [InlineData("RDP-Tcp", null)]
    [InlineData("", null)]
    public void WinStationMapsToRemoteFxInstance(string station, string? instance) =>
        Assert.Equal(instance, RemoteDisplayMath.InstanceForWinStation(station));

    [Fact] // first Windows 365 field run: the model said "found no problem" on an inconclusive (idle screen) run
    public void InconclusiveNarration_MustNotSayAllClear_TemplateGivesTheReason()
    {
        var idle = Stats(Repeat(Idle, 60)) with { Udp = true, RttMs = 10 };
        var ev = Ev(idle) with { Gaps = ["the remote screen changed in only 0 of 60 seconds; keep using the session (scroll, switch windows) while the check runs"] };
        var rep = Report.ReportDocument.Create("r-1", new Engine.DiagnoseRequest("screen-slow", "quick"), P, ev, [], 20, 15);
        var facts = NarrationFacts.From(rep);
        Assert.Equal("Inconclusive", facts.Verdict);
        Assert.Contains(NarrationGuard.Check("The check found no problem for this symptom. No specific cause was identified because some signals were off or evidence couldn't be collected.", [], facts),
            p => p.Contains("inconclusive"));
        Assert.Contains(NarrationGuard.Check("The check found no problem for the screen-slow symptom. All checked factors, including process usage and network performance, are normal.", [], facts),
            p => p.Contains("inconclusive"));
        Assert.Empty(NarrationGuard.Check("The check could not reach a verdict: the remote screen changed in only 0 of 60 seconds. Keep using the session, for example scroll or switch windows, while the check runs.", [], facts));
        var template = Narrator.Template(facts);
        Assert.Contains("changed in only 0 of 60 seconds", template);
        Assert.Empty(NarrationGuard.Check(template, [], facts));
    }

    [Fact]
    public void HealthyNarration_AllClearStillAllowed()
    {
        var ev = Ev(Stats(Repeat(Clean, 60)));
        var facts = NarrationFacts.From(Report.ReportDocument.Create("r-1", new Engine.DiagnoseRequest("screen-slow", "quick"), P, ev, [], 0, 15));
        Assert.Empty(NarrationGuard.Check("The check found no problem for this symptom. The remote session looked normal.", [], facts));
    }
}
