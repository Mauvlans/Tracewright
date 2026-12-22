using Tracewright.Core.Collectors;
using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

/// <summary>A process keeps the CPU busy while the PC is supposed to be idle. Judged from CPU time per process over the
/// window (Tracewright and its trace tools excluded). Windows' own kernel ("System") is IDLE-002's job.</summary>
public sealed class Idle001BusyProcess : IRule
{
    public string Id => "IDLE-001";
    public static readonly IReadOnlySet<string> KernelProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "System", "Secure System", "Registry", "Interrupts" };

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        if (e.Processes is not { Unavailable: null } ps) return null;
        var top = ps.Top.FirstOrDefault(p => !KernelProcesses.Contains(p.Name));
        if (top is null) return null;
        var th = t.Idle001;
        var spinning = top.Cores >= th.ProcessCores;                                         // one runaway thread or more
        var busyPc = ps.TotalCpuPercent >= th.TotalCpuPercent && top.CpuPercent >= th.ProcessPercent;
        if (!spinning && !busyPc) return null;

        var who = Label(top);
        var temporary = top.Kind == "maintenance";
        var title = $"{who} is keeping the CPU busy while the PC is idle ({top.Cores:0.##} of a core, {top.CpuPercent:0.#}% of the PC)" +
                    (temporary ? ": usually temporary" : "");
        var active = ps.UserActiveSeconds is { } a && a > th.UserActivePercent / 100 * ps.WindowSeconds;
        var source = $"Process CPU time · {ps.WindowSeconds:0} s";
        var items = new List<EvidenceItem>
        {
            new($"CPU used by {top.Name} (cores)", top.Cores, th.ProcessCores, source),
            new($"CPU used by {top.Name} (% of the whole PC)", top.CpuPercent, th.ProcessPercent, source),
            new("CPU used by all apps and services (% of the whole PC, Tracewright excluded)", ps.TotalCpuPercent, th.TotalCpuPercent, source),
        };
        if (ps.UserActiveSeconds is { } u)
            items.Add(new("Seconds with keyboard/mouse use during the check", u, Math.Round(th.UserActivePercent / 100 * ps.WindowSeconds), "GetLastInputInfo"));
        // Someone using the PC means it wasn't idle: still worth reporting, but not as the cause of an *idle* symptom.
        return new Finding(Id, title, active ? FindingKind.Contributing : FindingKind.Cause,
            active ? 2 : temporary ? 3 : 4, items, top.Name);
    }

    public static string Label(ProcessCpu p)
    {
        var services = p.Services.Count > 0 ? $" (service{(p.Services.Count > 1 ? "s" : "")} {string.Join(", ", p.Services.Take(3))})" : "";
        return p.KnownAs is { } k ? $"{k}: {p.Name}{services}" : $"{p.Name}{services}{(p.Company is { Length: > 0 } c ? $" from {c}" : "")}";
    }
}
