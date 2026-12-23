using System.Globalization;
using Tracewright.Core.Model;
using Tracewright.Core.Presentation;
using Tracewright.Core.Report;

namespace Tracewright.Core.Reasoning;

public record FactFinding(string Id, string Kind, string Title, string Plain, IReadOnlyList<EvidenceItem> Evidence);
public record FactDriver(string Driver, int Cpu, double PercentOfCpu);
public record FactSender(string Source, string Protocol, double PacketsPerSecond, double SharePercent);
public record FactProcess(string Process, string? KnownAs, double Cores, double PercentOfPc);
public record FactRemote(double PictureQualityPercent, double FramesDrawnPerSecond, double FramesSentPerSecond, double RoundTripMs,
    bool Udp, int SecondsWithScreenChanges);

/// <summary>The only thing the model sees: a small, already-decided summary of the run. Nothing here is free text from
/// the machine except names that came out of measurements (driver files, IPs, adapter names), which are length-capped.</summary>
public record NarrationFacts(string Symptom, string Verdict, string VerdictDetail, double UptimeMinutes, double GateMinutes,
    bool PreGate, IReadOnlyList<FactFinding> Findings, IReadOnlyList<FactDriver> TopInterruptDrivers,
    IReadOnlyList<FactSender> BroadcastSenders, int AiWorkloads, IReadOnlyList<FactProcess>? BusiestProcesses = null,
    FactRemote? RemoteSession = null, IReadOnlyList<string>? Gaps = null)
{
    public static NarrationFacts From(ReportDocument r)
    {
        var v = Presentation.Verdict.From(r.ExitCode);
        var t = r.Trace;
        return new NarrationFacts(r.Symptom, v.Title, v.Detail, r.Machine.UptimeMinutes, r.Machine.GateMinutes, r.Machine.PreGate,
            r.Findings.Select(f => new FactFinding(f.RuleId, f.Kind.ToString(), Cap(f.Title, 160), RuleExplanations.For(f, r.Processes).Headline,
                f.Evidence.Take(6).Select(e => e with { Metric = Cap(e.Metric, 120), Value = Math.Round(e.Value, 2), Threshold = Math.Round(e.Threshold, 2), Source = Cap(e.Source, 80) }).ToArray())).ToArray(),
            t?.DpcStacks?.Modules.Where(m => !Rules.Cpu001DpcHog.Dispatchers.Contains(m.Module)).Take(3)
                .Select(m => new FactDriver(Cap(m.Module, 40), m.WorstCpu, Math.Round(m.WorstCpuPercent, 2))).ToArray() ?? [],
            t?.Packets?.Sources.Take(3).Select(s => new FactSender(Cap(s.Source, 45), Cap(s.Protocol, 30), Math.Round(s.Pps, 1), Math.Round(s.SharePercent, 1))).ToArray() ?? [],
            r.Ai?.Workloads.Count ?? 0,
            r.Processes?.Top.Where(p => p.Cores >= 0.05).Take(3).Select(p => new FactProcess(Cap(p.Name, 60), p.KnownAs is { } k ? Cap(k, 90) : null,
                Math.Round(p.Cores, 2), Math.Round(p.CpuPercent, 1))).ToArray(),
            r.Remote?.Primary is { } rs ? new FactRemote(Math.Round(rs.FrameQuality, 0), Math.Round(rs.InputFps, 1), Math.Round(rs.OutputFps, 1),
                Math.Round(rs.RttMs, 0), rs.Udp, rs.ActiveSeconds) : null,
            r.Gaps.Take(3).Select(g => Cap(g, 240)).ToArray());
    }

    /// <summary>Every number the narrative may cite.</summary>
    public IReadOnlyList<double> Numbers()
    {
        var n = new List<double> { UptimeMinutes, GateMinutes, Findings.Count, AiWorkloads };
        foreach (var f in Findings) foreach (var e in f.Evidence) { n.Add(e.Value); n.Add(e.Threshold); }
        foreach (var d in TopInterruptDrivers) { n.Add(d.Cpu); n.Add(d.PercentOfCpu); }
        foreach (var s in BroadcastSenders) { n.Add(s.PacketsPerSecond); n.Add(s.SharePercent); }
        foreach (var p in BusiestProcesses ?? []) { n.Add(p.Cores); n.Add(p.PercentOfPc); }
        if (RemoteSession is { } rs) n.AddRange([rs.PictureQualityPercent, rs.FramesDrawnPerSecond, rs.FramesSentPerSecond, rs.RoundTripMs, rs.SecondsWithScreenChanges]);
        foreach (var text in Findings.SelectMany(f => new[] { f.Title, f.Plain }.Concat(f.Evidence.Select(e => e.Metric))).Append(VerdictDetail).Concat(Gaps ?? []))
            n.AddRange(NarrationGuard.NumbersIn(text));
        return n;
    }

    /// <summary>Every driver/IP/MAC-like name the narrative may cite.</summary>
    public IReadOnlySet<string> Names()
    {
        var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in Findings.SelectMany(f => new[] { f.Title, f.Plain }.Concat(f.Evidence.Select(e => e.Metric))))
            foreach (var name in NarrationGuard.NamesIn(text)) s.Add(name);
        foreach (var d in TopInterruptDrivers) s.Add(d.Driver);
        foreach (var x in BroadcastSenders) s.Add(x.Source);
        foreach (var p in BusiestProcesses ?? []) { s.Add(p.Process); foreach (var n in NarrationGuard.NamesIn(p.Process)) s.Add(n); }
        return s;
    }

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max];
}
