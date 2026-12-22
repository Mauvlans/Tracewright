namespace Tracewright.Core.Ai;

public enum AiKind { Assistant, CodingAgent, ModelServer, WindowsAi, RuntimeUser, CloudClient }

/// <summary>What Tracewright knows about one process (no content: names, libraries, ports, remote host names).</summary>
/// <param name="Services">Display names of the Windows services a shared host (svchost.exe) runs, so the user sees
/// "Windows service: X" instead of a bare "svchost".</param>
public record ProcessFacts(int Pid, string Name, string? Path, IReadOnlyList<string> Modules,
    IReadOnlyList<int> ListeningPorts, IReadOnlyList<string> RemoteHosts, IReadOnlyList<string>? Services = null);

public record AiWorkload(string App, AiKind Kind, IReadOnlyList<int> Pids, IReadOnlyList<string> Evidence,
    IReadOnlyList<string> CloudServices, double CpuPercent, long MemoryBytes, double AcceleratorPercent, long GpuMemoryBytes);

/// <param name="CpuPercent">Share of the whole machine (all cores), like Task Manager.</param>
public record ProcessUsage(double CpuPercent, long MemoryBytes, double AcceleratorPercent, long GpuMemoryBytes);

public record AiSnapshot(IReadOnlyList<AiWorkload> Workloads, double WindowSeconds, int LogicalCpus, long TotalMemoryBytes,
    bool CloudDetection, string? Unavailable)
{
    public double TotalCpuPercent => Workloads.Sum(w => w.CpuPercent);
    public long TotalMemoryUsedBytes => Workloads.Sum(w => w.MemoryBytes);
}

public static class AiKinds
{
    public static string Label(AiKind k) => k switch
    {
        AiKind.Assistant => "AI assistant",
        AiKind.CodingAgent => "Coding agent",
        AiKind.ModelServer => "Local model server",
        AiKind.WindowsAi => "Windows AI feature",
        AiKind.RuntimeUser => "Runs an AI model locally",
        AiKind.CloudClient => "Uses a cloud AI service",
        _ => k.ToString(),
    };
}
