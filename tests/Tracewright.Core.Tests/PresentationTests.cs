using System.Text.Json;
using Tracewright.Core.Collectors;
using Tracewright.Core.Engine;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Presentation;
using Tracewright.Core.Report;
using Tracewright.Core.Rules;
using Tracewright.Core.Store;

namespace Tracewright.Core.Tests;

public class PresentationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-pres-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }

    [Fact]
    public void Playbook_HasEndUserSummary() =>
        Assert.False(string.IsNullOrWhiteSpace(PlaybookLoader.Load(TestFiles.Content("playbooks", "network-slow.yaml")).Summary));

    [Theory]
    [InlineData("NET-001")]
    [InlineData("CPU-001")]
    [InlineData("NET-005")]
    public void EveryShippedRule_HasPlainExplanation(string id)
    {
        var x = RuleExplanations.For(id);
        Assert.False(string.IsNullOrWhiteSpace(x.Headline));
        Assert.False(string.IsNullOrWhiteSpace(x.WhatItMeans));
        Assert.NotEmpty(x.WhatToDo);
    }

    [Fact]
    public void RuleCatalog_And_Explanations_StayInSync()
    {
        var p = PlaybookLoader.LoadAll(TestFiles.Content("playbooks"));
        foreach (var id in p.SelectMany(x => x.Rules).Distinct()) Assert.NotNull(RuleExplanations.For(id));
    }

    [Fact]
    public void UnknownRule_FallsBackWithoutThrowing() => Assert.Contains("X-9", RuleExplanations.For("X-9").Headline);

    [Theory]
    [InlineData(0, Tone.Good)]
    [InlineData(10, Tone.Bad)]
    [InlineData(20, Tone.Warn)]
    [InlineData(40, Tone.Warn)]
    [InlineData(1, Tone.Bad)]
    public void Verdict_FromExitCode(int exit, Tone tone)
    {
        var v = Verdict.From(exit);
        Assert.Equal(tone, v.Tone);
        Assert.False(string.IsNullOrWhiteSpace(v.Title));
    }

    [Fact]
    public void LiveMetrics_TracksPhysicalAdaptersOnly_MaxCpuDpcPlusIsr()
    {
        var m = new LiveMetrics([
            new AdapterInfo("Ethernet", "Intel(R) Ethernet #2", true, true, 1),
            new AdapterInfo("vEthernet", "Hyper-V Virtual Ethernet Adapter", true, false, 1)]);
        var t = DateTimeOffset.Now;
        m.Add(new SampleTick(CounterNames.NonUnicast, "Hyper-V Virtual Ethernet Adapter", 9999, t));
        m.Add(new SampleTick(CounterNames.NonUnicast, "Intel[R] Ethernet _2", 4812, t));
        m.Add(new SampleTick(CounterNames.Dpc, "0,0", 10, t));
        m.Add(new SampleTick(CounterNames.Isr, "0,0", 8.4, t));
        m.Add(new SampleTick(CounterNames.Dpc, "0,1", 2, t));
        m.Add(new SampleTick(CounterNames.Dpc, "_Total", 50, t));
        m.Add(new SampleTick(CounterNames.Retransmits, "", 37, t));
        Assert.Equal(4812, m.NonUnicastPps);
        Assert.Equal(18.4, m.WorstCpuInterruptPercent, 3);
        Assert.Equal(37, m.RetransmitsPerSec);
        Assert.Equal(4812, m.NonUnicastHistory.Last());
    }

    [Fact] // found on the VM: two physical NICs doubled the history rate and filled the sparkline in 30 s
    public void LiveMetrics_OneHistoryPointPerSample_NotPerAdapter()
    {
        var m = new LiveMetrics([new AdapterInfo("A", "A", true, true, 1), new AdapterInfo("B", "B", true, true, 1)]);
        var t = DateTimeOffset.Now;
        m.Add(new SampleTick(CounterNames.NonUnicast, "A", 10, t));
        m.Add(new SampleTick(CounterNames.NonUnicast, "B", 5000, t));
        Assert.Single(m.NonUnicastHistory);
        Assert.Equal(5000, m.NonUnicastHistory.Last());
        m.Add(new SampleTick(CounterNames.NonUnicast, "A", 10, t.AddSeconds(1)));
        Assert.Equal(2, m.NonUnicastHistory.Count);
    }

    [Fact]
    public void LiveMetrics_HistoryIsBounded()
    {
        var m = new LiveMetrics([new AdapterInfo("E", "E", true, true, 1)]);
        var t0 = DateTimeOffset.Now;
        for (var i = 0; i < 500; i++) m.Add(new SampleTick(CounterNames.NonUnicast, "E", i, t0.AddSeconds(i)));
        Assert.Equal(LiveMetrics.HistoryLength, m.NonUnicastHistory.Count);
        Assert.Equal(499, m.NonUnicastHistory.Last());
    }

    [Fact]
    public void RunHistory_LoadsNewestFirst_SkipsBrokenRuns()
    {
        var store = new RunStore(root);
        var e = JsonSerializer.Deserialize<Evidence>(File.ReadAllText(TestFiles.Fixture("nov-storm")), TracewrightJson.Options)!;
        var p = PlaybookLoader.Load(TestFiles.Content("playbooks", "network-slow.yaml"));
        foreach (var (when, exit) in new[] { (new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), 0), (new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero), 10) })
        {
            var dir = store.Create(when);
            store.Write(dir, "report.json", ReportDocument.Create(Path.GetFileName(dir), new DiagnoseRequest("network-slow", "quick"), p, e, [], exit, 15));
        }
        var broken = store.Create(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
        File.WriteAllText(Path.Combine(broken, "report.json"), "{ not json");
        store.Create(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero)); // cancelled/in-progress: no report

        var runs = RunHistory.Load(root);
        Assert.Equal(new[] { "r-20261202-090000", "r-20261201-090000" }, runs.Select(r => r.Report.RunId));
        Assert.Equal(10, runs[0].Report.ExitCode);
    }

    [Fact]
    public void InventoryRows_FlattensAllLayers_MinifilterVendorFromDriver()
    {
        var snap = new InventorySnapshot(
            [new DriverInfo("WdFilter", @"C:\\x\\WdFilter.sys", "4.18", "Microsoft Windows", false),
             new DriverInfo("edrflt", @"C:\\x\\edrflt.sys", "2.1", "Fabrikam", true)],
            [new MiniFilterInfo("WdFilter", "328010", 10), new MiniFilterInfo("edrflt", "321410", 4)],
            [new LwfBinding("Ethernet", "INSECURE_NPCAP", "Npcap Packet Driver", true), new LwfBinding("Ethernet", "ms_pacer", "QoS Packet Scheduler", true)],
            [new AdapterInfo("Ethernet", "Intel NIC", true, true, 1_000_000_000)],
            new Dictionary<string, string>());
        var rows = InventoryRows.From(snap);
        Assert.Equal(7, rows.Count);
        var edr = Assert.Single(rows, r => r.Layer == InventoryRows.MiniFilters && r.Name == "edrflt");
        Assert.True(edr.ThirdParty);
        Assert.Equal("Fabrikam", edr.Vendor);
        Assert.True(rows.Single(r => r.Name == "Npcap Packet Driver").ThirdParty);
        Assert.False(rows.Single(r => r.Name == "QoS Packet Scheduler").ThirdParty);
        Assert.Contains("1000 Mbps", rows.Single(r => r.Layer == InventoryRows.Adapters).Version);
    }

    [Fact] // found on the VM: runs written by M1 (before gaps/gateMinutes existed) must still open
    public void RunHistory_LegacyReportWithoutGaps_NormalizesToEmpty()
    {
        var dir = Path.Combine(root, "r-20261213-193215");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "report.json"), """
            {"schemaVersion":"1","runId":"r-20261213-193215","symptom":"network-slow","depth":"quick","playbookHash":"x",
             "machine":{"uptimeMinutes":4442.3,"preGate":false},"findings":[],
             "inventorySummary":{"drivers":1,"thirdPartyDrivers":0,"miniFilters":0,"ndisFilters":0,"adapters":1,"unavailable":{}},"exitCode":0}
            """);
        var run = Assert.Single(RunHistory.Load(root));
        Assert.NotNull(run.Report.Gaps);
        Assert.Empty(run.Report.Gaps);
        Assert.Equal(15, run.Report.Machine.GateMinutes);
        Assert.Equal(new DateTime(2026, 12, 13, 19, 32, 15), run.When);
    }

    [Fact]
    public void InventoryRows_VersionTrimmedToNumber_ThirdPartyFirst()
    {
        var snap = new InventorySnapshot(
            [new DriverInfo("ACPI", "p", "10.0.26100.1 (WinBuild.160101.0800)", "Microsoft Windows", false),
             new DriverInfo("zz3p", "p", "2.1", "Fabrikam", true)], [], [], [], new Dictionary<string, string>());
        var rows = InventoryRows.From(snap);
        Assert.Equal("zz3p", rows[0].Name);
        Assert.Equal("10.0.26100.1", rows.Single(r => r.Name == "ACPI").Version);
    }

    [Fact]
    public void RunHistory_MissingRoot_Empty() => Assert.Empty(RunHistory.Load(Path.Combine(root, "nope")));

    [Fact]
    public void FindingSpecific_NamesSenderAndDriver_InPlainWords()
    {
        var storm = RuleExplanations.For(new Tracewright.Core.Model.Finding("NET-001", "Non-unicast storm on Ethernet from 192.168.1.61 (SSDP)", Tracewright.Core.Model.FindingKind.Cause, 3, []));
        Assert.Equal("192.168.1.61 is flooding your network with SSDP traffic", storm.Headline);
        Assert.Contains(storm.WhatToDo, s => s.Contains("192.168.1.61") && s.Contains("router"));
        var hog = RuleExplanations.For(new Tracewright.Core.Model.Finding("CPU-001", "DPC/ISR hogging on CPU 3 by vpnflt.sys", Tracewright.Core.Model.FindingKind.Cause, 3, []));
        Assert.Equal("vpnflt.sys is keeping a CPU core busy with interrupts", hog.Headline);
        var plain = RuleExplanations.For(new Tracewright.Core.Model.Finding("NET-001", "Non-unicast storm on Ethernet", Tracewright.Core.Model.FindingKind.Cause, 3, []));
        Assert.Equal(RuleExplanations.For("NET-001"), plain);
        Assert.DoesNotContain(plain.WhatToDo, s => s.Contains("future version"));
    }
}
