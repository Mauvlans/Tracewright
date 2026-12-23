using System.Text.Json;
using Tracewright.Core.Collectors;
using Tracewright.Core.Engine;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Rules;
using Tracewright.Core.Store;

namespace Tracewright.Core.Tests;

public class OrchestratorTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-runs-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }

    private static Evidence Fixture(string name) =>
        JsonSerializer.Deserialize<Evidence>(File.ReadAllText(TestFiles.Fixture(name)), TracewrightJson.Options)!;

    private sealed class FakeInventory(InventorySnapshot s) : IInventoryCollector
    {
        public Task<InventorySnapshot> CollectAsync(CancellationToken ct) => Task.FromResult(s);
    }

    private sealed class FakeSampler(IReadOnlyList<CounterSeries> series, bool cancel = false) : ICounterSampler
    {
        public TimeSpan? Duration;
        public async Task<IReadOnlyList<CounterSeries>> SampleAsync(IReadOnlyList<CounterSpec> specs, TimeSpan duration,
            TimeSpan interval, IProgress<SampleTick>? progress, CancellationToken ct)
        {
            Duration = duration;
            if (cancel) { await Task.Yield(); throw new OperationCanceledException(ct); }
            return series;
        }
    }

    private sealed class FakeUptime(TimeSpan t) : IUptimeProvider { public TimeSpan Uptime => t; }
    private sealed class FakeProcesses(int? active) : IProcessCpuCollector
    {
        public Task<ProcessCpuSnapshot> CollectAsync(TimeSpan window, CancellationToken ct) =>
            Task.FromResult(new ProcessCpuSnapshot(120, 16, 8.3, 0.1, [new ProcessCpu("app.exe", 10, 1.2, 0.19, [])], active));
    }

    [Theory] // maintainer's desktop: 45 of 120 s with keyboard/mouse; a quiet result then can't be called healthy
    [InlineData(45, 20)]
    [InlineData(3, 0)]
    [InlineData(null, 0)]
    public async Task CpuIdle_PcInUse_QuietResultIsInconclusive(int? active, int exit)
    {
        var e = Fixture("nov-storm");
        var counters = new[]
        {
            new CounterSeries(CounterNames.CpuTotal, "", 8, 9, 12, 120),
            new CounterSeries(CounterNames.Dpc, "0,0", 0.5, 0.6, 1, 120),
            new CounterSeries(CounterNames.Isr, "0,0", 0.1, 0.1, 0.2, 120),
        };
        var o = new DiagnoseOrchestrator(new FakeInventory(e.Inventory), new FakeSampler(counters), new FakeUptime(TimeSpan.FromHours(9)),
            RuleCatalog.CreateEngine(), new RunStore(root), Path.Combine(AppContext.BaseDirectory, "content"), processes: new FakeProcesses(active));
        var r = await o.RunAsync(new DiagnoseRequest("cpu-idle", "quick"), NoProgress, default);
        Assert.Equal(exit, r.ExitCode);
        Assert.Equal(exit == 20, r.Report.Gaps.Any(g => g.Contains("in use for 45 of 120 seconds")));
    }

    private sealed class FakeRemote(Tracewright.Core.Remote.RemoteDisplaySnapshot s) : Tracewright.Core.Remote.IRemoteDisplayCollector
    {
        public Task<Tracewright.Core.Remote.RemoteDisplaySnapshot> CollectAsync(TimeSpan window, CancellationToken ct) => Task.FromResult(s);
    }

    [Theory]
    [InlineData(-1, 20, "no remote session")]          // run on a PC with no session
    [InlineData(4, 20, "changed in only 4 of 60")]     // session, but the screen barely changed
    [InlineData(60, 0, null)]                          // healthy session in use
    [InlineData(-2, 10, null)]                         // throttled session: finding, no gap
    public async Task ScreenSlow_GapsWhenThereIsNothingToJudge(int active, int exit, string? gap)
    {
        var clean = new Tracewright.Core.Remote.RemoteSample(80, 31, 31, 0, 0, 0, 25, 12, 0, 130_000, 0, 0);
        var idle = clean with { InputFps = 0, OutputFps = 0, FrameQuality = 100 };
        var bad = clean with { FrameQuality = 60, OutputFps = 1.5, SkippedNetwork = 32, TcpRttMs = 150 };
        var samples = active switch
        {
            -2 => Enumerable.Repeat(bad, 60).ToArray(),
            >= 0 => [.. Enumerable.Repeat(clean, active), .. Enumerable.Repeat(idle, 60 - active)],
            _ => [],
        };
        var snap = new Tracewright.Core.Remote.RemoteDisplaySnapshot(false, null, 60,
            samples.Length == 0 ? [] : [Tracewright.Core.Remote.RemoteDisplayMath.Aggregate("RDP-Tcp 0", samples)]);
        var counters = new[] { new CounterSeries(CounterNames.CpuTotal, "", 8, 9, 12, 60), new CounterSeries(CounterNames.Dpc, "0,0", 0.5, 0.6, 1, 60),
            new CounterSeries(CounterNames.Isr, "0,0", 0.1, 0.1, 0.2, 60) };
        var o = new DiagnoseOrchestrator(new FakeInventory(Fixture("nov-storm").Inventory), new FakeSampler(counters), new FakeUptime(TimeSpan.FromHours(9)),
            RuleCatalog.CreateEngine(), new RunStore(root), Path.Combine(AppContext.BaseDirectory, "content"), processes: new FakeProcesses(0), remote: new FakeRemote(snap));
        var r = await o.RunAsync(new DiagnoseRequest("screen-slow", "quick"), NoProgress, default);
        Assert.Equal(exit, r.ExitCode);
        if (gap is null) Assert.Empty(r.Report.Gaps); else Assert.Contains(r.Report.Gaps, g => g.Contains(gap));
    }

    private (DiagnoseOrchestrator o, FakeSampler s) Make(string fixture, bool cancel = false)
    {
        var e = Fixture(fixture);
        var sampler = new FakeSampler(e.Counters, cancel);
        var o = new DiagnoseOrchestrator(new FakeInventory(e.Inventory), sampler, new FakeUptime(e.Uptime),
            RuleCatalog.CreateEngine(), new RunStore(root), Path.Combine(AppContext.BaseDirectory, "content"));
        return (o, sampler);
    }

    private static readonly Progress<RunEvent> NoProgress = new(_ => { });

    [Fact]
    public async Task Run_NovStormFakes_WritesFourFilesAndExit10()
    {
        var (o, s) = Make("nov-storm");
        var r = await o.RunAsync(new DiagnoseRequest("network-slow", "quick"), NoProgress, default);
        Assert.Equal(10, r.ExitCode);
        Assert.Equal(TimeSpan.FromSeconds(60), s.Duration);
        Assert.Matches(@"^r-\d{8}-\d{6}$", r.RunId);
        foreach (var f in new[] { "inventory.json", "evidence.json", "findings.json", "report.json" })
            Assert.True(File.Exists(Path.Combine(r.RunDir, f)), f);
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(r.RunDir, "report.json")));
        Assert.Equal(10, report.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal("NET-001", report.RootElement.GetProperty("findings")[0].GetProperty("ruleId").GetString());
        Assert.Equal(64, report.RootElement.GetProperty("playbookHash").GetString()!.Length);
    }

    [Fact] // M5: the explanation is a separate step, stored in report.json, and never changes the verdict
    public async Task Run_WithNarrator_StoresNarration_AsItsOwnStep_VerdictUnchanged()
    {
        var e = Fixture("nov-storm");
        var events = new List<RunEvent>();
        var o = new DiagnoseOrchestrator(new FakeInventory(e.Inventory), new FakeSampler(e.Counters), new FakeUptime(e.Uptime),
            RuleCatalog.CreateEngine(), new RunStore(root), Path.Combine(AppContext.BaseDirectory, "content"),
            narrate: (rep, ct) => new Tracewright.Core.Reasoning.Narrator(null, "sys").NarrateAsync(rep, ct));
        var r = await o.RunAsync(new DiagnoseRequest("network-slow", "quick"), new SyncProgressForTests<RunEvent>(events.Add), default);
        Assert.Equal(10, r.ExitCode);
        Assert.StartsWith("Problem found", r.Report.Narration!.Narrative);
        Assert.Contains(events, x => x.Message == "Explanation: template");
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(r.RunDir, "report.json")));
        Assert.Contains("Main cause", doc.RootElement.GetProperty("narration").GetProperty("narrative").GetString());
    }

    private sealed class SyncProgressForTests<T>(Action<T> a) : IProgress<T> { public void Report(T v) => a(v); }

    private sealed class FakeAi(Tracewright.Core.Ai.AiSnapshot snap) : Tracewright.Core.Ai.IAiCollector
    {
        public TimeSpan? Window;
        public Task<Tracewright.Core.Ai.AiSnapshot> CollectAsync(TimeSpan window, CancellationToken ct) { Window = window; return Task.FromResult(snap); }
    }

    [Fact]
    public async Task Run_WithAiCollector_SameWindow_ReportCarriesAi_Ai001Contributes()
    {
        var e = Fixture("healthy-desktop");
        var heavy = new Tracewright.Core.Ai.AiWorkload("Ollama", Tracewright.Core.Ai.AiKind.ModelServer, [1], ["process name ollama.exe is Ollama"], [], 40, 9L << 30, 90, 6L << 30);
        var ai = new FakeAi(new Tracewright.Core.Ai.AiSnapshot([heavy], 60, 8, 16L << 30, true, null));
        var o = new DiagnoseOrchestrator(new FakeInventory(e.Inventory), new FakeSampler(e.Counters), new FakeUptime(e.Uptime),
            RuleCatalog.CreateEngine(), new RunStore(root), Path.Combine(AppContext.BaseDirectory, "content"), ai);
        var events = new List<RunEvent>();
        var r = await o.RunAsync(new DiagnoseRequest("network-slow", "quick"), new SyncProgress(events.Add), default);
        Assert.Equal(TimeSpan.FromSeconds(60), ai.Window);
        Assert.Equal("Ollama", Assert.Single(r.Report.Ai!.Workloads).App);
        Assert.Equal(FindingKind.Contributing, Assert.Single(r.Findings, f => f.RuleId == "AI-001").Kind);
        Assert.Equal(20, r.ExitCode); // contributing only → inconclusive, never "healthy"
        Assert.Contains(events, ev => ev.Message.StartsWith("AI workloads: 1 found"));
    }

    private sealed class FakeTrace(Tracewright.Core.Trace.TraceDigest d) : Tracewright.Core.Trace.ITraceCollector
    {
        public int Calls; public TimeSpan Window; public string? Keep;
        public Task<Tracewright.Core.Trace.TraceDigest> CaptureAsync(TimeSpan window, string? keepRawIn, CancellationToken ct, bool packets = true)
        { Calls++; Window = window; Keep = keepRawIn; return Task.FromResult(d); }
    }

    private DiagnoseOrchestrator WithTrace(Evidence e, FakeTrace t) => new(new FakeInventory(e.Inventory), new FakeSampler(e.Counters),
        new FakeUptime(e.Uptime), RuleCatalog.CreateEngine(), new RunStore(root), Path.Combine(AppContext.BaseDirectory, "content"), null, t);

    [Fact]
    public async Task Standard_RunsTrace_SameWindow_StormSourceInTitle_Schema2()
    {
        var src = new Tracewright.Core.Trace.PacketSource("192.168.1.61", "02:00:00:00:00:3d", "SSDP", 4600, 92, 1, new Dictionary<string, long> { ["SSDP"] = 1 });
        var t = new FakeTrace(new Tracewright.Core.Trace.TraceDigest(120, new(120, 8, 3, [], []), new(120, 1, 1, 5000, 0, [src]), []));
        var events = new List<RunEvent>();
        var r = await WithTrace(Fixture("nov-storm"), t).RunAsync(new DiagnoseRequest("network-slow", "standard", KeepTrace: true), new SyncProgress(events.Add), default);
        Assert.Equal(1, t.Calls);
        Assert.Equal(TimeSpan.FromSeconds(120), t.Window);
        Assert.Equal(r.RunDir, t.Keep);
        Assert.Equal("2", r.Evidence.SchemaVersion);
        Assert.EndsWith("from 192.168.1.61 (SSDP)", Assert.Single(r.Findings, f => f.RuleId == "NET-001").Title);
        Assert.Contains(events, ev => ev.Message.StartsWith("Kernel trace: no DPC/ISR activity · top non-unicast 192.168.1.61 (SSDP) 92%"));
    }

    [Fact]
    public async Task Quick_NeverTraces()
    {
        var t = new FakeTrace(new(60, null, null, []));
        var r = await WithTrace(Fixture("healthy-desktop"), t).RunAsync(new DiagnoseRequest("network-slow", "quick"), new Progress<RunEvent>(), default);
        Assert.Equal(0, t.Calls);
        Assert.Equal("1", r.Evidence.SchemaVersion);
        Assert.Null(r.Evidence.Trace);
    }

    [Fact]
    public async Task TraceFailure_IsNoted_ButNeverMakesHealthyInconclusive()
    {
        var t = new FakeTrace(new(120, null, null, ["Packet Monitor (pktmon) is already in use by another capture"]));
        var events = new List<RunEvent>();
        var r = await WithTrace(Fixture("healthy-desktop"), t).RunAsync(new DiagnoseRequest("network-slow", "standard"), new SyncProgress(events.Add), default);
        Assert.Equal(0, r.ExitCode);
        Assert.Empty(r.Evidence.Gaps!);
        Assert.Contains("already in use", r.Report.Trace!.Notes.Single());
        Assert.Contains(events, ev => ev.Message.StartsWith("Kernel trace: not captured") && ev.Warning);
    }

    private sealed class SyncProgress(Action<RunEvent> a) : IProgress<RunEvent> { public void Report(RunEvent v) => a(v); }

    [Fact]
    public async Task Run_Healthy_Exit0()
    {
        var r = await Make("healthy-desktop").o.RunAsync(new DiagnoseRequest("network-slow", "quick"), NoProgress, default);
        Assert.Equal(0, r.ExitCode);
        Assert.Empty(r.Findings);
    }

    [Fact]
    public async Task Run_PreGateHealthy_Exit40()
    {
        var e = Fixture("healthy-desktop");
        var o = new DiagnoseOrchestrator(new FakeInventory(e.Inventory), new FakeSampler(e.Counters),
            new FakeUptime(TimeSpan.FromMinutes(3)), RuleCatalog.CreateEngine(), new RunStore(root),
            Path.Combine(AppContext.BaseDirectory, "content"));
        var r = await o.RunAsync(new DiagnoseRequest("network-slow", "quick"), NoProgress, default);
        Assert.True(r.Evidence.PreGate);
        Assert.Equal(40, r.ExitCode);
    }

    [Fact]
    public async Task Run_Cancelled_LeavesNoRunDir()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Make("nov-storm", cancel: true).o.RunAsync(new DiagnoseRequest("network-slow", "quick"), NoProgress, default));
        Assert.False(Directory.Exists(root) && Directory.EnumerateDirectories(root).Any());
    }

    [Fact]
    public async Task Run_UnknownSymptom_ThrowsArgument()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            Make("nov-storm").o.RunAsync(new DiagnoseRequest("printer-on-fire", "quick"), NoProgress, default));
        Assert.Contains("network-slow", ex.Message);
    }

    [Fact]
    public async Task Run_UnknownDepth_ThrowsArgument() =>
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Make("nov-storm").o.RunAsync(new DiagnoseRequest("network-slow", "deep"), NoProgress, default));

    [Theory]
    [InlineData(new[] { "Cause" }, false, 10)]
    [InlineData(new[] { "Contributing" }, false, 20)]
    [InlineData(new string[0], true, 40)]
    [InlineData(new string[0], false, 0)]
    [InlineData(new[] { "Cause" }, true, 10)]
    public void ExitCodes_From(string[] kinds, bool preGate, int expected) =>
        Assert.Equal(expected, ExitCodes.From(kinds.Select(k =>
            new Finding("X", "t", Enum.Parse<FindingKind>(k), 3, [])).ToArray(), preGate));
}
