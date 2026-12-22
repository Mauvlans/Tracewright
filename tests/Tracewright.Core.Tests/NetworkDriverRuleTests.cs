using System.Text.Json;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Rules;
using Tracewright.Core.Trace;

namespace Tracewright.Core.Tests;

public class NetworkDriverRuleTests
{
    private static Evidence Fixture(string name) =>
        JsonSerializer.Deserialize<Evidence>(File.ReadAllText(TestFiles.Fixture(name)), TracewrightJson.Options)!;
    private static RuleThresholds T => RuleThresholds.Load(TestFiles.Content("rules.yaml"));
    private static Playbook P => PlaybookLoader.Load(TestFiles.Content("playbooks", "network-slow.yaml"));

    private static readonly NetworkComponent[] Net =
    [
        new("netkvm.sys", NetRole.NicDriver, "Red Hat VirtIO Ethernet Adapter", true),
        new("vpnflt.sys", NetRole.NdisFilter, "Contoso VPN filter", true),
        new("edrnet.sys", NetRole.WfpCallout, "edrnet", true),
    ];

    private static CounterSeries[] HotCpu(double dpc) =>
        [new(CounterNames.Dpc, "0,0", dpc, dpc, dpc, 120), new(CounterNames.Dpc, "0,1", 0.2, 0.2, 0.2, 120),
         new(CounterNames.Dpc, "0,2", 0.1, 0.1, 0.1, 120), new(CounterNames.Dpc, "0,3", 0.1, 0.1, 0.1, 120)];

    private static Evidence With(double counterDpc, params StackModule[] modules)
    {
        var e = Fixture("healthy-desktop");
        return e with
        {
            Counters = HotCpu(counterDpc),
            Inventory = e.Inventory with { Network = Net },
            Trace = new TraceDigest(120, null, null, [], new DpcStackDigest(500_000, 40_000, modules, [])),
        };
    }

    private static StackModule M(string module, double pct, long self = 1000) => new(module, 10_000, self, 50, 0, pct);

    [Fact]
    public void Net002_WfpAddOnOverThreshold_NamedAsCause_AndCpu001Yields()
    {
        var e = With(12, M("ndis.sys", 11, 100), M("edrnet.sys", 9, 8000));
        var f = RuleCatalog.CreateEngine().Run(e, P, T);
        var net = Assert.Single(f, x => x.RuleId == "NET-002");
        Assert.Equal("Network add-on edrnet.sys (edrnet) costs 9% of CPU 0 inspecting traffic", net.Title);
        Assert.Equal(FindingKind.Cause, net.Kind);
        Assert.DoesNotContain(f, x => x.RuleId == "CPU-001"); // same driver: the specific rule wins
    }

    [Fact]
    public void Net003_FilterOverThreshold_Named()
    {
        var f = new Net003LwfCost().Evaluate(With(8, M("vpnflt.sys", 6.5)), T)!;
        Assert.Equal("Network filter vpnflt.sys (Contoso VPN filter) costs 6.5% of CPU 0 on every packet", f.Title);
        Assert.Equal("vpnflt.sys", f.Subject);
    }

    [Fact]
    public void QuietPerfMon_NoNetworkDriverFindings_EvenIfStacksLookBusy()
    {
        var e = With(2, M("vpnflt.sys", 20), M("edrnet.sys", 20));
        Assert.Null(new Net002WfpCalloutCost().Evaluate(e, T));
        Assert.Null(new Net003LwfCost().Evaluate(e, T));
    }

    [Fact]
    public void NicDriverAndWindowsModules_NeverNet002Or003()
    {
        var e = With(12, M("netkvm.sys", 11), M("tcpip.sys", 11), M("ndis.sys", 11));
        Assert.Null(new Net002WfpCalloutCost().Evaluate(e, T));
        Assert.Null(new Net003LwfCost().Evaluate(e, T));
    }

    [Fact]
    public void NoInventoryRoles_OrNoStacks_NoClaim()
    {
        var e = With(12, M("vpnflt.sys", 9));
        Assert.Null(new Net003LwfCost().Evaluate(e with { Inventory = e.Inventory with { Network = null } }, T));
        Assert.Null(new Net003LwfCost().Evaluate(e with { Trace = null }, T));
    }

    [Fact]
    public void WithStorm_NetworkDriverFindingsAreContributing()
    {
        var storm = Fixture("nov-storm");
        var e = With(12, M("edrnet.sys", 9)) with { Counters = storm.Counters.Concat(HotCpu(12)).ToArray(), Inventory = storm.Inventory with { Network = Net } };
        var f = RuleCatalog.CreateEngine().Run(e, P, T);
        Assert.Equal(FindingKind.Cause, f.Single(x => x.RuleId == "NET-001").Kind);
        Assert.Equal(FindingKind.Contributing, f.Single(x => x.RuleId == "NET-002").Kind);
    }

    [Fact]
    public void Net004_RssOff_WithOneHotCpu_Contributing_OnlyWhenBacked()
    {
        var e = Fixture("healthy-desktop");
        var off = e.Inventory with { Adapters = [new AdapterInfo("Ethernet", "Intel", true, true, 1_000_000_000, "e1d.sys", RssEnabled: false)] };
        var hot = e with { Counters = HotCpu(9), Inventory = off };
        var f = new Net004RssOff().Evaluate(hot, T)!;
        Assert.Equal(FindingKind.Contributing, f.Kind);
        Assert.Contains("Ethernet", f.Title);
        Assert.Null(new Net004RssOff().Evaluate(hot with { Counters = HotCpu(2) }, T));                  // not busy: RSS state is irrelevant
        Assert.Null(new Net004RssOff().Evaluate(hot with { Inventory = off with { Adapters = [off.Adapters[0] with { RssEnabled = true, RssQueues = 4 }] } }, T));
        Assert.Null(new Net004RssOff().Evaluate(hot with { Counters = HotCpu(9).Take(2).ToArray() }, T)); // 2 CPUs: RSS can't help much
    }
}
