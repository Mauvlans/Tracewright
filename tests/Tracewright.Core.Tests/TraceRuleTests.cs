using System.Text.Json;
using Tracewright.Core.Model;
using Tracewright.Core.Rules;
using Tracewright.Core.Trace;

namespace Tracewright.Core.Tests;

public class TraceRuleTests
{
    private static Evidence Fixture(string name) =>
        JsonSerializer.Deserialize<Evidence>(File.ReadAllText(TestFiles.Fixture(name)), TracewrightJson.Options)!;
    private static RuleThresholds T => RuleThresholds.Load(TestFiles.Content("rules.yaml"));

    private static PacketDigest Packets(double share, double nonUnicastPps = 5000) => new(60, 300_000, 300_000, nonUnicastPps, 0,
        [new PacketSource("192.168.1.61", "02:00:00:00:00:3d", "SSDP", nonUnicastPps * share / 100, share, 1, new Dictionary<string, long> { ["SSDP"] = 1 }),
         new PacketSource("192.168.1.7", "02:00:00:00:00:07", "mDNS", 10, 100 - share, 1, new Dictionary<string, long> { ["mDNS"] = 1 })]);

    private static DpcIsrDigest Drivers(params DriverTime[] d) => new(60, 4, d.Length == 0 ? 0 : d.Max(x => x.WorstCpuPercent), d, []);
    private static DriverTime D(string m, double worst, int cpu = 0) => new(m, worst * 600, 0, 1000, cpu, worst, worst / 4, 900);

    [Fact]
    public void Net001_WithTrace_NamesDominantSource_AndCitesShares()
    {
        var e = Fixture("nov-storm") with { Trace = new TraceDigest(60, null, Packets(92), []) };
        var f = new Net001NonUnicastStorm().Evaluate(e, T)!;
        Assert.EndsWith("from 192.168.1.61 (SSDP)", f.Title);
        Assert.Contains(f.Evidence, i => i.Metric.StartsWith("Non-unicast share from 192.168.1.61 (SSDP") && i.Value == 92 && i.Source == "Trace: pktmon");
    }

    [Fact] // Adam's PC: pktmon is owned by Defender for Endpoint, so packets come from the NDIS capture driver
    public void Net001_CitesTheCaptureMethodActuallyUsed()
    {
        var e = Fixture("nov-storm") with { Trace = new TraceDigest(60, null, Packets(92) with { Method = "NDIS capture (netsh trace)" }, []) };
        Assert.Contains(new Net001NonUnicastStorm().Evaluate(e, T)!.Evidence, i => i.Source == "Trace: NDIS capture (netsh trace)");
    }

    [Fact]
    public void Cpu001_NeverBlamesOurOwnCaptureDriver()
    {
        var stacks = new DpcStackDigest(500_000, 30_000, [new StackModule("ndiscap.sys", 22_000, 20_000, 73, 0, 18)], []);
        var e = Fixture("healthy-desktop") with { Counters = [], Trace = new TraceDigest(120, null, null, [], stacks) };
        Assert.DoesNotContain("ndiscap", new Cpu001DpcHog().Evaluate(e, T)?.Title ?? "");
    }

    [Fact] // Wi-Fi laptop: PerfMon saw the broadcasts, the trace saw almost none -> never name a sender from crumbs
    public void Net001_TraceMissedTheStorm_NamesNoSender()
    {
        var e = Fixture("nov-storm") with { Trace = new TraceDigest(60, null, Packets(92) with { NonUnicastPps = 3 }, []) };
        var f = new Net001NonUnicastStorm().Evaluate(e, T)!;
        Assert.DoesNotContain(" from ", f.Title);
        Assert.Contains(f.Evidence, i => i.Metric.StartsWith("Non-unicast packets/sec the packet trace captured"));
    }

    [Fact]
    public void Net001_NoDominantSource_DoesNotNameOne()
    {
        var e = Fixture("nov-storm") with { Trace = new TraceDigest(60, null, Packets(40), []) };
        Assert.DoesNotContain(" from ", new Net001NonUnicastStorm().Evaluate(e, T)!.Title);
    }

    [Fact]
    public void Net001_TraceButNoStorm_StaysSilent_AndNoTraceKeepsOldBehaviour()
    {
        var healthy = Fixture("healthy-desktop");
        Assert.Null(new Net001NonUnicastStorm().Evaluate(healthy with { Trace = new TraceDigest(60, null, Packets(92, 20), []) }, T));
        Assert.Equal(new Net001NonUnicastStorm().Evaluate(Fixture("nov-storm"), T)!.Title,
            new Net001NonUnicastStorm().Evaluate(Fixture("nov-storm") with { Trace = new TraceDigest(60, null, null, []) }, T)!.Title);
    }

    [Fact]
    public void Net001_TraceOnly_StormFiresFromPackets()
    {
        var e = Fixture("healthy-desktop") with { Counters = [], Trace = new TraceDigest(60, null, Packets(92), []) };
        Assert.Equal("Non-unicast storm from 192.168.1.61 (SSDP)", new Net001NonUnicastStorm().Evaluate(e, T)!.Title);
    }

    [Fact]
    public void Cpu001_WithTrace_NamesHogDriver()
    {
        var e = Fixture("healthy-desktop") with { Counters = [],  Trace = new TraceDigest(60, Drivers(D("vpnflt.sys", 24, 3), D("ndis.sys", 4)), null, []) };
        var f = new Cpu001DpcHog().Evaluate(e, T)!;
        Assert.Equal("DPC/ISR hogging on CPU 3 by vpnflt.sys", f.Title);
        Assert.Contains(f.Evidence, i => i.Metric.StartsWith("DPC+ISR time of vpnflt.sys on CPU 3") && i.Value == 24);
    }

    [Fact]
    public void Cpu001_DriversBelowThreshold_NoFinding_UnknownNeverNamed()
    {
        var e = Fixture("healthy-desktop") with { Trace = new TraceDigest(60, Drivers(D("unknown", 40), D("ndis.sys", 4)), null, []) };
        Assert.Null(new Cpu001DpcHog().Evaluate(e, T));
    }

    [Fact] // lab VM: storm DPC time is owned by ExecutionContext.sys (NDIS dispatch), not the NIC driver
    public void Cpu001_DispatcherNeverNamedAsHog_SaysStackNeeded()
    {
        var e = Fixture("healthy-desktop") with { Counters = [],  Trace = new TraceDigest(60, Drivers(D("executioncontext.sys", 30, 0), D("ndis.sys", 12)), null, []) };
        var f = new Cpu001DpcHog().Evaluate(e, T)!;
        Assert.DoesNotContain(" by ", f.Title);
        Assert.Contains("Windows network/driver dispatch (executioncontext.sys)", f.Title);
    }

    [Fact]
    public void Cpu001_Stacks_NameTheWorkerUnderTheDispatcher()
    {
        var stacks = new DpcStackDigest(10000, 3000,
        [
            new StackModule("executioncontext.sys", 3000, 50, 100, 0, 30),
            new StackModule("ndis.sys", 3000, 400, 100, 0, 30),
            new StackModule("netkvm.sys", 3000, 900, 100, 0, 30),
            new StackModule("vpnflt.sys", 2000, 1500, 66.7, 0, 20),
        ], []);
        var e = Fixture("healthy-desktop") with { Counters = [],  Trace = new TraceDigest(60, Drivers(D("executioncontext.sys", 30)), null, [], stacks) };
        var f = new Cpu001DpcHog().Evaluate(e, T)!;
        Assert.Equal("DPC/ISR hogging on CPU 0 by vpnflt.sys", f.Title);
        Assert.Contains(f.Evidence, i => i.Metric.StartsWith("DPC/ISR time with vpnflt.sys on the stack") && i.Value == 20);
        Assert.DoesNotContain(f.Evidence, i => i.Metric.Contains("with ndis.sys"));
    }

    [Fact] // Adam's PC: PerfMon measured 3.8% DPC+ISR on CPU 0 while a (buggy) trace digest claimed 20% for nvlddmkm.sys
    public void Cpu001_TraceCannotOverruleQuietPerfMon()
    {
        var stacks = new DpcStackDigest(169_085, 8368, [new StackModule("nvlddmkm.sys", 3007, 1957, 35.9, 0, 20)], []);
        var e = Fixture("healthy-desktop") with { Trace = new TraceDigest(121, Drivers(D("dxgkrnl.sys", 2.2)), null, [], stacks) };
        Assert.Contains(e.Counters, c => c.Name == CounterNames.Dpc);
        Assert.Null(new Cpu001DpcHog().Evaluate(e, T));
    }

    [Fact]
    public void Cpu001_PerfMonHot_TraceNamesTheDriver()
    {
        var hot = new CounterSeries(CounterNames.Dpc, "0,3", 18, 25, 30, 120);
        var stacks = new DpcStackDigest(500_000, 30_000, [new StackModule("ndis.sys", 22_000, 100, 73, 3, 18), new StackModule("vpnflt.sys", 21_000, 15_000, 70, 3, 17)], []);
        var e = Fixture("healthy-desktop") with { Counters = [hot], Trace = new TraceDigest(120, null, null, [], stacks) };
        Assert.Equal("DPC/ISR hogging on CPU 0,3 by vpnflt.sys", new Cpu001DpcHog().Evaluate(e, T)!.Title);
    }

    [Fact]
    public void Evidence_WithTrace_RoundTripsJson()
    {
        var e = Fixture("nov-storm") with { Trace = new TraceDigest(60, Drivers(D("ndis.sys", 4)), Packets(92), ["note"]) };
        var back = JsonSerializer.Deserialize<Evidence>(JsonSerializer.Serialize(e, TracewrightJson.Options), TracewrightJson.Options)!;
        Assert.Equal("192.168.1.61", back.Trace!.Packets!.Sources[0].Source);
        Assert.Equal("ndis.sys", back.Trace.DpcIsr!.Drivers[0].Module);
        Assert.Equal(92, back.Trace.Packets.Sources[0].SharePercent);
    }
}
