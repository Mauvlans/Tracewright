using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Tracewright.Core.Rules;

public sealed record RuleThresholds
{
    public Net001Thresholds Net001 { get; init; } = new();
    public Cpu001Thresholds Cpu001 { get; init; } = new();
    public Net005Thresholds Net005 { get; init; } = new();
    public GateThresholds Gate { get; init; } = new();
    public Ai001Thresholds Ai001 { get; init; } = new();
    public DriverDpcThresholds Net002 { get; init; } = new();
    public DriverDpcThresholds Net003 { get; init; } = new();
    public Net004Thresholds Net004 { get; init; } = new();
    public Idle001Thresholds Idle001 { get; init; } = new();
    public Idle002Thresholds Idle002 { get; init; } = new();
    public RdpThresholds Rdp { get; init; } = new();

    public static RuleThresholds Load(string yamlPath)
    {
        using var reader = File.OpenText(yamlPath);
        var thresholds = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithDuplicateKeyChecking()
            .Build().Deserialize<RuleThresholds>(reader);
        if (thresholds is null || thresholds.Net001 is null || thresholds.Cpu001 is null ||
            thresholds.Net005 is null || thresholds.Gate is null ||
            !Positive(thresholds.Net001.NonUnicastPps) || !Positive(thresholds.Net001.RatioToUnicast) ||
            !Positive(thresholds.Net001.TopSourceSharePercent) || !Positive(thresholds.Net001.TraceCoveragePercent) ||
            !Positive(thresholds.Cpu001.DpcPercent) || !Positive(thresholds.Net005.RetransPerSec) ||
            !Positive(thresholds.Gate.Minutes) || thresholds.Gate.Minutes >= TimeSpan.MaxValue.TotalMinutes ||
            thresholds.Ai001 is null || !Positive(thresholds.Ai001.CpuPercent) || !Positive(thresholds.Ai001.MemoryPercent) ||
            !Positive(thresholds.Ai001.AcceleratorPercent) ||
            thresholds.Net002 is null || !Positive(thresholds.Net002.DpcPercent) || thresholds.Net003 is null || !Positive(thresholds.Net003.DpcPercent) ||
            thresholds.Net004 is null || !Positive(thresholds.Net004.DpcPercent) || thresholds.Net004.MinCpus < 2 ||
            thresholds.Idle001 is null || !Positive(thresholds.Idle001.ProcessCores) || !Positive(thresholds.Idle001.ProcessPercent) ||
            !Positive(thresholds.Idle001.TotalCpuPercent) || !Positive(thresholds.Idle001.UserActivePercent) ||
            thresholds.Idle002 is null || !Positive(thresholds.Idle002.SystemCores) || !Positive(thresholds.Idle002.DriverSharePercent) ||
            thresholds.Rdp is null || thresholds.Rdp.MinActiveSeconds < 1 || !Positive(thresholds.Rdp.SkippedFramesPerSec) ||
            !Positive(thresholds.Rdp.FrameQualityPercent) || !Positive(thresholds.Rdp.RttMs) || !Positive(thresholds.Rdp.EncodeMs) ||
            !Positive(thresholds.Rdp.InputDelayMs) || !Positive(thresholds.Rdp.HostCpuPercent))
            throw new InvalidDataException("Rule thresholds must be finite positive values; sections cannot be null.");
        return thresholds;
    }

    private static bool Positive(double value) => double.IsFinite(value) && value > 0;
}

public sealed record Net001Thresholds
{
    public double NonUnicastPps { get; init; } = 1000;
    public double RatioToUnicast { get; init; } = 0.5;
    /// <summary>With a packet trace: name the top source in the title when it sends at least this share of non-unicast.</summary>
    public double TopSourceSharePercent { get; init; } = 50;
    /// <summary>The trace must have captured at least this % of PerfMon's non-unicast rate to name senders.</summary>
    public double TraceCoveragePercent { get; init; } = 25;
}

public sealed record Cpu001Thresholds
{
    public double DpcPercent { get; init; } = 10;
}

public sealed record Net005Thresholds
{
    public double RetransPerSec { get; init; } = 20;
}

public sealed record DriverDpcThresholds
{
    /// <summary>% of one CPU (wall clock) in DPC/ISR with this driver on the stack.</summary>
    public double DpcPercent { get; init; } = 5;
}

public sealed record Net004Thresholds
{
    public double DpcPercent { get; init; } = 5;
    public int MinCpus { get; init; } = 4;
}

public sealed record Ai001Thresholds
{
    public double CpuPercent { get; init; } = 25;
    public double MemoryPercent { get; init; } = 25;
    public double AcceleratorPercent { get; init; } = 50;
}

public sealed record Idle001Thresholds
{
    /// <summary>One process using at least this many cores (0.5 = half of one core) on its own.</summary>
    public double ProcessCores { get; init; } = 0.5;
    /// <summary>...or: the whole PC at least TotalCpuPercent busy and the top process at least ProcessPercent of it.</summary>
    public double ProcessPercent { get; init; } = 3;
    public double TotalCpuPercent { get; init; } = 10;
    /// <summary>Keyboard/mouse use for more than this % of the window means the PC wasn't idle (finding → contributing).</summary>
    public double UserActivePercent { get; init; } = 20;
}

public sealed record Idle002Thresholds
{
    /// <summary>System process (kernel worker threads) CPU, in cores.</summary>
    public double SystemCores { get; init; } = 0.25;
    /// <summary>A driver is named when it is on at least this % of the System-thread CPU samples.</summary>
    public double DriverSharePercent { get; init; } = 30;
}

public sealed record RdpThresholds
{
    /// <summary>Seconds with screen changes needed before quality/skip numbers mean anything.</summary>
    public int MinActiveSeconds { get; init; } = 10;
    public double SkippedFramesPerSec { get; init; } = 2;
    /// <summary>Average picture quality while the screen changes, % of the source.</summary>
    public double FrameQualityPercent { get; init; } = 70;
    public double RttMs { get; init; } = 150;
    /// <summary>Microsoft: average encoding time should stay under 33 ms.</summary>
    public double EncodeMs { get; init; } = 33;
    public double InputDelayMs { get; init; } = 200;
    /// <summary>Whole remote PC CPU busy while the session is in use.</summary>
    public double HostCpuPercent { get; init; } = 90;
}

public sealed record GateThresholds
{
    public double Minutes { get; init; } = 15;
}
