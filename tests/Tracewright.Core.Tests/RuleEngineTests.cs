using System.Text.Json;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Rules;

namespace Tracewright.Core.Tests;

public class RuleEngineTests
{
    private const string NonUnicast = @"\Network Interface(*)\Packets Received Non-Unicast/sec";
    private const string Unicast = @"\Network Interface(*)\Packets Received Unicast/sec";
    private const string Dpc = @"\Processor Information(*)\% DPC Time";
    private const string Retrans = @"\TCPv4\Segments Retransmitted/sec";
    private static RuleThresholds Thresholds => RuleThresholds.Load(TestFiles.Content("rules.yaml"));
    private static Playbook Playbook => PlaybookLoader.Load(TestFiles.Content("playbooks", "network-slow.yaml"));
    private static RuleEngine Engine => new([new Net005Retransmits(), new Cpu001DpcHog(), new Net001NonUnicastStorm(), new Ai001ResourceContention()]);
    private static Evidence Load(string fixture) => JsonSerializer.Deserialize<Evidence>(File.ReadAllText(TestFiles.Fixture(fixture)), TracewrightJson.Options)!;
    private static Evidence Change(Evidence e, string metric, double value) => e with
    {
        Counters = e.Counters.Select(c => c.Name == metric ? c with { Avg = value } : c).ToArray()
    };

    [Fact]
    public void NovStorm_Net001Cause_Cpu001Contributing()
    {
        var findings = Engine.Run(Load("nov-storm"), Playbook, Thresholds);
        Assert.Equal(new[] { "NET-001", "CPU-001" }, findings.Select(f => f.RuleId));
        Assert.Equal(FindingKind.Cause, findings[0].Kind);
        Assert.Equal(3, findings[0].Confidence);
        Assert.Equal(FindingKind.Contributing, findings[1].Kind);
        Assert.Contains(findings[0].Evidence, i => i.Value == 4812 && i.Source.Contains("Ethernet"));
        Assert.Contains(findings[1].Evidence, i => i.Value == 18.4 && i.Source.Contains("0,0"));
    }

    [Fact]
    public void Healthy_NoFindings() => Assert.Empty(Engine.Run(Load("healthy-desktop"), Playbook, Thresholds));

    [Fact]
    public void PreGate_CapsConfidenceAt2()
    {
        var findings = Engine.Run(Load("pre-gate-storm"), Playbook, Thresholds);
        Assert.Equal(2, findings.Count);
        Assert.All(findings, f => Assert.Equal(2, f.Confidence));
    }

    [Theory]
    [InlineData(14.99, 2)]
    [InlineData(15, 3)]
    [InlineData(23, 3)]
    public void UptimeGate_UsesConfiguredMinutesEvenIfFlagWasNotSet(double minutes, int confidence)
    {
        var e = Load("nov-storm") with { Uptime = TimeSpan.FromMinutes(minutes), PreGate = false };
        Assert.All(Engine.Run(e, Playbook, Thresholds), f => Assert.Equal(confidence, f.Confidence));
    }

    [Fact]
    public void TwoAdapters_DisconnectedVirtualIgnored()
    {
        var e = Load("nov-storm");
        var disconnected = new AdapterInfo("Disconnected", "Disconnected NIC", false, true, 0);
        e = e with
        {
            Inventory = e.Inventory with { Adapters = [.. e.Inventory.Adapters, disconnected] },
            Counters = [.. e.Counters, new CounterSeries(NonUnicast, "Disconnected NIC", 9000, 9000, 9000, 60)]
        };
        var finding = Assert.Single(Engine.Run(e, Playbook, Thresholds), f => f.RuleId == "NET-001");
        Assert.All(finding.Evidence, i => Assert.Contains("Ethernet", i.Source));
        Assert.DoesNotContain(finding.Evidence, i => i.Source.Contains("Hyper-V") || i.Source.Contains("Disconnected"));
        e = e with { Inventory = e.Inventory with { Adapters = e.Inventory.Adapters.Select(a => a with { Up = false }).ToArray() } };
        Assert.DoesNotContain(Engine.Run(e, Playbook, Thresholds), f => f.RuleId == "NET-001");
    }

    [Theory]
    [InlineData("Intel(R) Ethernet #2/PCI", "Intel[R] Ethernet _2_PCI")]
    [InlineData("vEthernet (Default Switch)", "vEthernet [Default Switch]")]
    [InlineData("Ethernet", "Ethernet")]
    public void AdapterInstance_NormalizesPerfMonSpecialCharacters(string description, string expected) =>
        Assert.Equal(expected, PerfMonInstanceName.Normalize(description));

    [Fact]
    public void Thresholds_FromYaml_Override()
    {
        using var file = new TempYaml("net001:\n  nonUnicastPps: 5000\n  ratioToUnicast: 3\n");
        var thresholds = RuleThresholds.Load(file.Path);
        Assert.Equal(5000, thresholds.Net001.NonUnicastPps);
        Assert.Equal(10, thresholds.Cpu001.DpcPercent);
        Assert.DoesNotContain(Engine.Run(Load("nov-storm"), Playbook, thresholds), f => f.RuleId == "NET-001");
    }

    [Fact]
    public void RateOverride_StillHonorsIndependentRatioTrigger()
    {
        using var file = new TempYaml("net001:\n  nonUnicastPps: 5000\n");
        var e = Load("nov-storm");
        var thresholds = RuleThresholds.Load(file.Path);
        Assert.Contains(Engine.Run(e, Playbook, thresholds), f => f.RuleId == "NET-001");
        Assert.DoesNotContain(Engine.Run(Change(e, Unicast, 20000), Playbook, thresholds), f => f.RuleId == "NET-001");
    }

    [Theory]
    [InlineData(1000, 2000, false)]
    [InlineData(1001, 20000, true)]
    [InlineData(300, 1, false)]
    [InlineData(301, 100, true)]
    [InlineData(301, 602, false)]
    [InlineData(301, 0, true)]
    public void Net001_StrictRateOrRatioWithVolumeFloor(double nonUnicast, double unicast, bool fires)
    {
        var e = Change(Change(Load("healthy-desktop"), NonUnicast, nonUnicast), Unicast, unicast);
        Assert.Equal(fires, Engine.Run(e, Playbook, Thresholds).Any(f => f.RuleId == "NET-001"));
    }

    [Fact]
    public void Net001_MissingUnicastCanUseAbsoluteRate()
    {
        var e = Load("nov-storm");
        e = e with { Counters = e.Counters.Where(c => c.Name != Unicast).ToArray() };
        Assert.Contains(Engine.Run(e, Playbook, Thresholds), f => f.RuleId == "NET-001");
        Assert.DoesNotContain(Engine.Run(Change(e, NonUnicast, 500), Playbook, Thresholds), f => f.RuleId == "NET-001");
    }

    [Theory]
    [InlineData(10, 20, false, false)]
    [InlineData(10.1, 37, true, false)]
    [InlineData(1.2, 20.1, false, true)]
    public void CpuAndRetransmits_RespectThresholdAndSuppression(double dpc, double retrans, bool cpu, bool loss)
    {
        // CPU-001 thresholds DPC + ISR; zero ISR so this test pins the DPC boundary alone.
        var e = Change(Change(Change(Load("healthy-desktop"), Dpc, dpc), CounterNames.Isr, 0), Retrans, retrans);
        var findings = Engine.Run(e, Playbook, Thresholds);
        Assert.Equal(cpu, findings.Any(f => f.RuleId == "CPU-001"));
        Assert.Equal(loss, findings.Any(f => f.RuleId == "NET-005"));
        if (cpu) Assert.Equal(FindingKind.Cause, Assert.Single(findings).Kind);
        if (loss)
        {
            Assert.Equal("Path/LAN loss likely", Assert.Single(findings).Title);
            Assert.Equal(FindingKind.Contributing, findings[0].Kind);
        }
    }

    [Fact]
    public void MissingCountersOrUnsampledCounters_DoNotFire()
    {
        var e = Load("nov-storm");
        Assert.Empty(Engine.Run(e with { Counters = [] }, Playbook, Thresholds));
        Assert.Empty(Engine.Run(e with { Counters = e.Counters.Select(c => c with { Samples = 0 }).ToArray() }, Playbook, Thresholds));
    }

    [Fact]
    public void Cpu_TotalIsNotAnIndividualCpu()
    {
        var e = Load("healthy-desktop");
        e = e with { Counters = [.. e.Counters, new CounterSeries(Dpc, "_Total", 90, 90, 90, 60)] };
        Assert.Empty(Engine.Run(e, Playbook, Thresholds));
    }

    [Fact]
    public void Engine_EnforcesNetFirstAndPreservesRemainingPlaybookOrder()
    {
        var order = new List<string>();
        var engine = new RuleEngine(new[] { "CPU-001", "NET-001", "NET-005", "AI-001" }.Select(id => new RecordingRule(id, order)));
        engine.Run(Load("healthy-desktop"), Playbook with { Rules = ["NET-005", "CPU-001", "NET-001"] }, Thresholds);
        Assert.Equal(new[] { "NET-001", "NET-005", "CPU-001" }, order);
    }

    [Fact]
    public void Engine_RejectsUnknownRuleInsteadOfSilentlySkippingIt() =>
        Assert.Throws<InvalidOperationException>(() => Engine.Run(Load("healthy-desktop"), Playbook with { Rules = ["TYPO"] }, Thresholds));

    [Fact]
    public void GateThreshold_FromYaml_OverridesDefault()
    {
        using var file = new TempYaml("gate: {minutes: 30}");
        Assert.All(Engine.Run(Load("nov-storm"), Playbook, RuleThresholds.Load(file.Path)), f => Assert.Equal(2, f.Confidence));
    }

    [Theory]
    [InlineData("net001: {unknown: 1}")]
    [InlineData("net001: {nonUnicastPps: -1}")]
    [InlineData("cpu001: {dpcPercent: .nan}")]
    [InlineData("gate: {minutes: 0}")]
    [InlineData("net005: null")]
    public void Thresholds_InvalidYaml_Throws(string yaml)
    {
        using var file = new TempYaml(yaml);
        Assert.ThrowsAny<Exception>(() => RuleThresholds.Load(file.Path));
    }

    private sealed class RecordingRule(string id, List<string> order) : IRule
    {
        public string Id => id;
        public Finding? Evaluate(Evidence e, RuleThresholds t) { order.Add(Id); return null; }
    }
}
