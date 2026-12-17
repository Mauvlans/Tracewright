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
            !Positive(thresholds.Net001.TopSourceSharePercent) ||
            !Positive(thresholds.Cpu001.DpcPercent) || !Positive(thresholds.Net005.RetransPerSec) ||
            !Positive(thresholds.Gate.Minutes) || thresholds.Gate.Minutes >= TimeSpan.MaxValue.TotalMinutes ||
            thresholds.Ai001 is null || !Positive(thresholds.Ai001.CpuPercent) || !Positive(thresholds.Ai001.MemoryPercent) ||
            !Positive(thresholds.Ai001.AcceleratorPercent))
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
}

public sealed record Cpu001Thresholds
{
    public double DpcPercent { get; init; } = 10;
}

public sealed record Net005Thresholds
{
    public double RetransPerSec { get; init; } = 20;
}

public sealed record Ai001Thresholds
{
    public double CpuPercent { get; init; } = 25;
    public double MemoryPercent { get; init; } = 25;
    public double AcceleratorPercent { get; init; } = 50;
}

public sealed record GateThresholds
{
    public double Minutes { get; init; } = 15;
}
