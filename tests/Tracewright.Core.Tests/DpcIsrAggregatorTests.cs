using Tracewright.Core.Trace;

namespace Tracewright.Core.Tests;

public class DpcIsrAggregatorTests
{
    private static readonly KernelModule[] Modules =
    [
        new("ndis.sys", 0xFFFFF800_10000000, 0x100000),
        new("vpnflt.sys", 0xFFFFF800_20000000, 0x20000),
        new("tcpip.sys", 0xFFFFF800_30000000, 0x300000),
    ];

    private static DpcIsrEvent Dpc(int cpu, ulong routine, double us) => new(DpcIsrKind.Dpc, cpu, routine, us);
    private static DpcIsrEvent Isr(int cpu, ulong routine, double us) => new(DpcIsrKind.Isr, cpu, routine, us);

    [Fact]
    public void Aggregates_ByModule_WorstCpu_AndMachineShare()
    {
        // 10 s window, 4 CPUs. vpnflt: 3000 ms of DPC on CPU 0 → 30% of CPU 0.
        var events = Enumerable.Range(0, 3000).Select(_ => Dpc(0, 0xFFFFF800_20000100, 1000))
            .Concat(Enumerable.Range(0, 500).Select(_ => Dpc(1, 0xFFFFF800_10000040, 1000)))
            .Concat(Enumerable.Range(0, 200).Select(_ => Isr(0, 0xFFFFF800_10000080, 500)))
            .Append(Dpc(2, 0xFFFFF800_20000100, 4200));
        var d = DpcIsrAggregator.Aggregate(events, Modules, windowSeconds: 10, logicalCpus: 4);

        var top = d.Drivers[0];
        Assert.Equal("vpnflt.sys", top.Module);
        Assert.Equal(3004.2, top.DpcMs);
        Assert.Equal(0, top.IsrMs);
        Assert.Equal(0, top.WorstCpu);
        Assert.Equal(30, top.WorstCpuPercent);
        Assert.Equal(7.51, top.MachinePercent); // 3004.2 ms of 40 000 CPU-ms
        Assert.Equal(4200, top.LongestUs);
        Assert.Equal(3001, top.Count);

        var ndis = d.Drivers[1];
        Assert.Equal("ndis.sys", ndis.Module);
        Assert.Equal(500, ndis.DpcMs);
        Assert.Equal(100, ndis.IsrMs);
        Assert.Equal(1, ndis.WorstCpu); // 500 ms on CPU 1 beats 100 ms ISR on CPU 0
        Assert.Equal(5, ndis.WorstCpuPercent);
        Assert.Equal(31, d.TotalDpcIsrPercentWorstCpu); // CPU 0: 3000 ms vpnflt DPC + 100 ms ndis ISR
    }

    [Fact]
    public void WorstCpu_CombinesDpcAndIsrOnTheSameCpu()
    {
        var d = DpcIsrAggregator.Aggregate([Dpc(3, 0xFFFFF800_10000000, 600_000), Isr(3, 0xFFFFF800_10000001, 400_000)], Modules, 10, 4);
        Assert.Equal(10, d.Drivers.Single().WorstCpuPercent); // 1000 ms on CPU 3 in a 10 s window
        Assert.Equal(3, d.Drivers.Single().WorstCpu);
    }

    [Fact]
    public void RoutineOutsideEveryModule_IsUnknown_AndNoted()
    {
        var d = DpcIsrAggregator.Aggregate([Dpc(0, 0x1234, 50), Dpc(0, 0xFFFFF800_10100000, 50)], Modules, 1, 1); // second is one past ndis end
        var u = Assert.Single(d.Drivers);
        Assert.Equal(DpcIsrAggregator.Unknown, u.Module);
        Assert.Equal(2, u.Count);
        Assert.Contains(d.Notes, n => n.Contains("2 DPC/ISR events"));
    }

    [Fact]
    public void KeepsTop10_ByWorstCpuPercent()
    {
        var mods = Enumerable.Range(0, 15).Select(i => new KernelModule($"d{i}.sys", (ulong)(i + 1) * 0x100000, 0x1000)).ToArray();
        var ev = mods.Select((m, i) => Dpc(0, m.Base + 8, (i + 1) * 100));
        var d = DpcIsrAggregator.Aggregate(ev, mods, 1, 1);
        Assert.Equal(10, d.Drivers.Count);
        Assert.Equal("d14.sys", d.Drivers[0].Module);
        Assert.Equal("d5.sys", d.Drivers[^1].Module);
    }

    [Fact]
    public void ModuleNames_AreFileNamesOnly_LowerCase()
    {
        var mods = new[] { new KernelModule(@"\SystemRoot\System32\drivers\NDIS.SYS", 0x1000, 0x1000) };
        Assert.Equal("ndis.sys", DpcIsrAggregator.Aggregate([Dpc(0, 0x1500, 10)], mods, 1, 1).Drivers.Single().Module);
    }

    [Fact]
    public void NoEvents_EmptyNotError()
    {
        var d = DpcIsrAggregator.Aggregate([], Modules, 60, 8);
        Assert.Empty(d.Drivers);
        Assert.Equal(0, d.TotalDpcIsrPercentWorstCpu);
    }
}
