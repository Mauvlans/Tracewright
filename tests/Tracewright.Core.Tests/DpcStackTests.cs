using Tracewright.Core.Trace;

namespace Tracewright.Core.Tests;

public class DpcStackTests
{
    private static readonly KernelModule[] Mods =
    [
        new(@"\SystemRoot\system32\ntoskrnl.exe", 0x1000_0000, 0x100_0000),
        new("ndis.sys", 0x2000_0000, 0x10_0000),
        new("executioncontext.sys", 0x2100_0000, 0x1_0000),
        new("netkvm.sys", 0x2200_0000, 0x2_0000),
        new("vpnflt.sys", 0x2300_0000, 0x1_0000),
    ];
    private const ulong Nt = 0x1000_0100, Ndis = 0x2000_0100, Ec = 0x2100_0100, Kvm = 0x2200_0100, Vpn = 0x2300_0100;

    private static ProfileSample S(int cpu, params ulong[] frames) => new(cpu, true, false, frames);
    private static ProfileSample Idle(int cpu) => new(cpu, false, false, [Nt]);

    [Fact]
    public void Inclusive_ReachesTheDriverUnderTheDispatcher()
    {
        // CPU 0: 1000 samples; 300 in DPC: ExecutionContext → ndis → netkvm (200 of them also → vpnflt filter, on top).
        var samples = Enumerable.Range(0, 700).Select(_ => Idle(0))
            .Concat(Enumerable.Range(0, 200).Select(_ => S(0, Vpn, Ndis, Kvm, Ndis, Ec, Nt)))
            .Concat(Enumerable.Range(0, 100).Select(_ => S(0, Kvm, Ndis, Ec, Nt)));
        var d = DpcStackAggregator.Aggregate(samples, Mods);
        Assert.Equal(1000, d.TotalSamples);
        Assert.Equal(300, d.DpcIsrSamples);
        var kvm = d.Modules.Single(m => m.Module == "netkvm.sys");
        Assert.Equal(300, kvm.InclusiveSamples);   // counted once per sample even though ndis appears twice
        Assert.Equal(100, kvm.SelfSamples);
        Assert.Equal(100, kvm.InclusivePercentOfDpcIsr);
        Assert.Equal(30, kvm.WorstCpuPercent);
        var vpn = d.Modules.Single(m => m.Module == "vpnflt.sys");
        Assert.Equal(200, vpn.SelfSamples);
        Assert.Equal(20, vpn.WorstCpuPercent);
        Assert.Equal(300, d.Modules.Single(m => m.Module == "ndis.sys").InclusiveSamples);
        Assert.Equal("ntoskrnl.exe", d.Modules.Single(m => m.Module == "ntoskrnl.exe").Module);
    }

    [Fact]
    public void WorstCpu_IsShareOfThatCpusSamples()
    {
        var samples = Enumerable.Range(0, 90).Select(_ => Idle(1)).Concat(Enumerable.Range(0, 10).Select(_ => S(1, Vpn, Ec)))
            .Concat(Enumerable.Range(0, 1000).Select(_ => Idle(0))).Concat(Enumerable.Range(0, 20).Select(_ => S(0, Vpn, Ec)));
        var vpn = DpcStackAggregator.Aggregate(samples, Mods).Modules.Single(m => m.Module == "vpnflt.sys");
        Assert.Equal(1, vpn.WorstCpu);
        Assert.Equal(10, vpn.WorstCpuPercent);
    }

    [Fact]
    public void NoStacks_Noted_UnresolvedFramesIgnored()
    {
        var d = DpcStackAggregator.Aggregate([new ProfileSample(0, false, true, []), S(0, 0xdead, Kvm)], Mods);
        Assert.Equal(2, d.DpcIsrSamples);
        Assert.Equal("netkvm.sys", Assert.Single(d.Modules).Module);
        Assert.Equal(1, d.Modules[0].SelfSamples);
        Assert.Contains(d.Notes, n => n.Contains("had no stack"));
    }
}
