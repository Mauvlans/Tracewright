using Tracewright.Core.Collectors;
using Tracewright.Core.Fixes;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Presentation;
using Tracewright.Core.Reasoning;
using Tracewright.Core.Rules;
using Tracewright.Core.Trace;

namespace Tracewright.Core.Tests;

public class CpuIdleTests
{
    private static readonly RuleThresholds T = RuleThresholds.Load(TestFiles.Content("rules.yaml"));
    private static readonly IdleCatalog Catalog = IdleCatalog.Load(TestFiles.Content("idle-catalog.yaml"));

    private static Evidence Ev(ProcessCpuSnapshot? p, TraceDigest? trace = null, IReadOnlyList<DriverInfo>? drivers = null) =>
        new("2", DateTimeOffset.Now, TimeSpan.FromHours(5), false, [],
            new InventorySnapshot(drivers ?? [], [], [], [], new Dictionary<string, string>()), [], null, trace, p);

    private static ProcessCpuSnapshot Snap(double total, int? active = 0, params ProcessCpu[] top) =>
        Catalog.Annotate(new ProcessCpuSnapshot(120, 8, total, 0.4, top, active));

    private static ProcessCpu P(string name, double cores, int cpus = 8, int pid = 1000, params string[] services) =>
        new(name, pid, Math.Round(100 * cores / cpus, 2), cores, services);

    [Fact]
    public void Math_TwoSnapshots_PerProcessAverages_ExcludesOwnToolsIdleAndNewProcessesFromZero()
    {
        var start = new Dictionary<int, (string, TimeSpan)>
        {
            [0] = ("Idle", TimeSpan.FromSeconds(1000)), [4] = ("System", TimeSpan.FromSeconds(10)),
            [100] = ("spinner.exe", TimeSpan.FromSeconds(5)), [200] = ("tw.exe", TimeSpan.Zero),
            [300] = ("old.exe", TimeSpan.FromSeconds(50)),
        };
        var end = new Dictionary<int, (string, TimeSpan)>
        {
            [0] = ("Idle", TimeSpan.FromSeconds(1900)), [4] = ("System", TimeSpan.FromSeconds(16)),
            [100] = ("spinner.exe", TimeSpan.FromSeconds(125)), [200] = ("tw.exe", TimeSpan.FromSeconds(30)),
            [300] = ("reused.exe", TimeSpan.FromSeconds(12)), // pid reused by a new process: counted from zero
            [400] = ("new.exe", TimeSpan.FromSeconds(3)),
        };
        var s = ProcessCpuMath.Build(start, end, TimeSpan.FromSeconds(120), 8,
            (pid, n) => ProcessCpuMath.OwnTools.Contains(n.Replace(".exe", ""), StringComparer.OrdinalIgnoreCase),
            pid => pid == 100 ? ["Svc"] : [], userActiveSeconds: 3);
        Assert.Equal(["spinner.exe", "reused.exe", "System", "new.exe"], s.Top.Select(p => p.Name).ToArray());
        Assert.Equal(1.0, s.Top[0].Cores);                     // 120 s of CPU in 120 s = one core
        Assert.Equal(12.5, s.Top[0].CpuPercent);               // of 8 CPUs
        Assert.Equal(["Svc"], s.Top[0].Services);
        Assert.Equal(Math.Round(100 * (120 + 12 + 6 + 3) / 960.0, 2), s.TotalCpuPercent);
        Assert.Equal(Math.Round(100 * 30 / 960.0, 2), s.ExcludedCpuPercent);
        Assert.Equal(3, s.UserActiveSeconds);
    }

    [Fact]
    public void Idle001_Spinner_IsCause_NamedWithCompany()
    {
        var f = new Idle001BusyProcess().Evaluate(Ev(Snap(14, 0, P("spinner.exe", 1.0) with { Company = "Contoso" }, P("other.exe", 0.1))), T)!;
        Assert.Equal(FindingKind.Cause, f.Kind);
        Assert.Equal("spinner.exe", f.Subject);
        Assert.StartsWith("spinner.exe from Contoso is keeping the CPU busy", f.Title);
        Assert.Contains(f.Evidence, x => x.Metric.Contains("cores") && x.Value == 1.0 && x.Threshold == 0.5);
    }

    [Fact]
    public void Idle001_QuietPc_NoFinding()
    {
        Assert.Null(new Idle001BusyProcess().Evaluate(Ev(Snap(2.1, 0, P("msedge.exe", 0.08), P("explorer.exe", 0.03))), T));
        Assert.Null(new Idle001BusyProcess().Evaluate(Ev(null), T));
    }

    [Fact]
    public void Idle001_SvchostByService_UsesCatalog_TemporaryWording()
    {
        var f = new Idle001BusyProcess().Evaluate(Ev(Snap(12, 0, P("svchost.exe", 0.9, services: "wuauserv"))), T)!;
        Assert.StartsWith("Windows Update checking for or downloading updates: svchost.exe (service wuauserv)", f.Title);
        Assert.EndsWith("usually temporary", f.Title);
        Assert.Equal(3, f.Confidence);
        var x = RuleExplanations.For(f);
        Assert.Equal("Windows Update checking for or downloading updates is keeping the CPU busy", x.Headline);
        Assert.Contains("stops on its own", x.WhatItMeans);
    }

    [Fact]
    public void Idle001_BusyPcRoute_SmallPerProcessShareOnFewCores()
    {
        // 4-core laptop at 12% overall; the top process is only 0.2 cores (5% of the PC) but that is above processPercent.
        var f = new Idle001BusyProcess().Evaluate(Ev(Snap(12, 0, P("MsMpEng.exe", 0.2, cpus: 4))), T)!;
        Assert.StartsWith("Microsoft Defender Antivirus scanning: MsMpEng.exe", f.Title);
        Assert.Equal(FindingKind.Cause, f.Kind);
    }

    [Fact]
    public void Idle001_UserWasActive_DowngradedToContributing()
    {
        var f = new Idle001BusyProcess().Evaluate(Ev(Snap(14, 60, P("game.exe", 1.5))), T)!;
        Assert.Equal(FindingKind.Contributing, f.Kind);
        Assert.Equal(2, f.Confidence);
    }

    [Fact]
    public void Idle001_SkipsKernelProcesses_Idle002TakesSystem()
    {
        var snap = Snap(10, 0, P("System", 0.6, pid: 4), P("explorer.exe", 0.05));
        Assert.Null(new Idle001BusyProcess().Evaluate(Ev(snap), T));
        var f = new Idle002KernelThreads().Evaluate(Ev(snap), T)!;
        Assert.Null(f.Subject);
        Assert.EndsWith("run the standard check to name the driver", f.Title);
    }

    [Fact]
    public void Idle002_TraceNamesThirdPartyDriver_IgnoringWindowsPlumbing()
    {
        var st = new DpcStackDigest(50_000, 30_000,
        [
            new StackModule("ntoskrnl.exe", 30_000, 10_000, 100, 0, 25),
            new StackModule("fltmgr.sys", 25_000, 0, 83, 0, 20),
            new StackModule("acmebackup.sys", 21_000, 15_000, 70, 0, 17.5),
        ], []);
        var trace = new TraceDigest(120, null, null, [], null, st);
        var drivers = new[] { new DriverInfo("acmebackup", @"C:\Windows\System32\drivers\acmebackup.sys", "1.0", "Acme", true) };
        var f = new Idle002KernelThreads().Evaluate(Ev(Snap(9, 0, P("System", 0.6, pid: 4)), trace, drivers), T)!;
        Assert.Equal("acmebackup.sys", f.Subject);
        Assert.Contains(f.Evidence, e => e.Source.Contains("third-party driver"));
        Assert.Equal("The driver acmebackup.sys is keeping the CPU busy inside Windows", RuleExplanations.For(f).Headline);
        Assert.Contains(FixCatalog.Propose(Ev(null), [f]), p => p.FixId == "vendor-update:acmebackup.sys");
    }

    [Fact]
    public void Engine_BusyProcessPlusUnnamedKernel_KernelIsContributing_CatalogAdviceInExplanation()
    {
        var snap = Snap(80, 0, P("MsMpEng.exe", 6.0), P("System", 0.3, pid: 4));
        var p = PlaybookLoader.Load(TestFiles.Content("playbooks", "cpu-idle.yaml"));
        var fs = RuleCatalog.CreateEngine().Run(Ev(snap), p, T);
        Assert.Equal(FindingKind.Cause, fs.Single(f => f.RuleId == "IDLE-001").Kind);
        Assert.Equal(FindingKind.Contributing, fs.Single(f => f.RuleId == "IDLE-002").Kind);
        var x = RuleExplanations.For(fs.Single(f => f.RuleId == "IDLE-001"), snap);
        Assert.Contains("Protection history", x.WhatToDo[0]);
        Assert.Contains("antivirus", x.WhatItMeans);
    }

    [Fact]
    public void StackAggregator_SystemThreadFilter_CountsOnlyPid4OutsideDpc()
    {
        var mods = new[] { new KernelModule(@"\SystemRoot\system32\drivers\acme.sys", 0x1000, 0x1000) };
        ProfileSample S(int pid, bool dpc) => new(0, dpc, false, [0x1100], pid);
        var d = DpcStackAggregator.Aggregate([S(4, false), S(4, false), S(4, true), S(1234, false)], mods, 1, 1, s => s.Pid == 4 && !s.InDpc && !s.InIsr);
        Assert.Equal(2, d.DpcIsrSamples);
        Assert.Equal("acme.sys", d.Modules.Single().Module);
    }

    [Fact]
    public void Fix_IdleProcess_IsRecommendationOnly_WithCatalogAdvice()
    {
        var snap = Snap(12, 0, P("SearchIndexer.exe", 0.8));
        var f = new Idle001BusyProcess().Evaluate(Ev(snap), T)!;
        var fix = Assert.Single(FixCatalog.Propose(Ev(snap), [f]));
        Assert.Null(fix.Action);
        Assert.Contains("Rebuild", fix.Why);
    }

    [Fact]
    public void Catalog_ShippedYaml_Loads_EveryEntryHasAdvice_NoDuplicateMatches()
    {
        Assert.NotEmpty(Catalog.Entries);
        Assert.All(Catalog.Entries, e => Assert.False(string.IsNullOrWhiteSpace(e.Advice)));
        var all = Catalog.Entries.SelectMany(e => e.Match).ToArray();
        Assert.Equal(all.Length, all.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Playbook_CpuIdle_NoPackets_RulesExist()
    {
        var p = PlaybookLoader.Load(TestFiles.Content("playbooks", "cpu-idle.yaml"));
        Assert.False(p.Packets);
        Assert.True(PlaybookLoader.Load(TestFiles.Content("playbooks", "network-slow.yaml")).Packets);
        var engine = RuleCatalog.CreateEngine();
        Assert.Empty(engine.Run(Ev(Snap(2, 0)), p, T)); // every listed rule resolves; quiet PC → no findings
    }

    [Fact]
    public void Narration_ProcessNamesAndNumbers_AreAllowedFacts()
    {
        var snap = Snap(14, 0, P("spinner.exe", 1.0));
        var ev = Ev(snap);
        var f = new Idle001BusyProcess().Evaluate(ev, T)!;
        var report = Report.ReportDocument.Create("r-1", new Engine.DiagnoseRequest("cpu-idle", "standard"),
            PlaybookLoader.Load(TestFiles.Content("playbooks", "cpu-idle.yaml")), ev, [f], 10, 15);
        var facts = NarrationFacts.From(report);
        Assert.Empty(NarrationGuard.Check("spinner.exe is keeping about 1 core busy, 12.5% of the PC, while nothing else is running.", ["IDLE-001"], facts));
        Assert.Contains(NarrationGuard.Check("notepad.exe is keeping the CPU busy while the PC is idle.", ["IDLE-001"], facts), p => p.Contains("notepad.exe"));
    }
}
