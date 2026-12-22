using System.Globalization;
using System.Text;
using Tracewright.Core.Engine;
using Tracewright.Core.Model;
using Tracewright.Core.Report;

namespace Tracewright.Core.Rendering;

/// <summary>Plain-text rendering for the CLI, matching sketches/001-fluent-app/cli.html. Console (ansi=true): colour + Unicode
/// glyphs. Redirected (ansi=false): pure ASCII, because Windows PowerShell 5.1 decodes captured native output as OEM.</summary>
public static class TextRenderer
{
    private const string Reset = "\u001b[0m", Bold = "\u001b[1m", Red = "\u001b[31m", Green = "\u001b[32m",
        Yellow = "\u001b[33m", Dim = "\u001b[90m";

    public static string? RenderEvent(RunEvent e, bool ansi)
    {
        string C(string code, string s) => ansi ? code + s + Reset : s;
        return e.Kind switch
        {
            RunEventKind.StepEnd => Ascii($" {(e.Warning ? C(Yellow, "!") : C(Green, ansi ? "✓" : "+"))} {e.Message.PadRight(78)} {C(Dim, Fmt(e.Elapsed))}", ansi),
            _ => null, // step-start, ticks and findings are shown by the summary / live UI, not as log lines
        };
    }

    public static string RenderSummary(ReportDocument r, bool ansi)
    {
        string C(string code, string s) => ansi ? code + s + Reset : s;
        var sb = new StringBuilder().AppendLine();
        if (r.Machine.PreGate)
            sb.AppendLine(C(Yellow, $"Uptime gate not met ({r.Machine.UptimeMinutes:0} min < {r.Machine.GateMinutes:0} min): confidence capped. Re-run after {r.Machine.GateMinutes:0} minutes of uptime."))
              .AppendLine();

        var causes = r.Findings.Where(f => f.Kind == FindingKind.Cause).ToArray();
        var contributing = r.Findings.Where(f => f.Kind == FindingKind.Contributing).ToArray();
        if (r.Findings.Count == 0 && r.Gaps.Count == 0) sb.AppendLine(C(Green, "No problems found") + " for this symptom at this depth.");
        if (r.Gaps.Count > 0)
        {
            sb.AppendLine(C(Yellow + Bold, "Inconclusive") + ": some evidence could not be collected, so \"healthy\" can't be claimed.");
            foreach (var g in r.Gaps) sb.AppendLine($"  • {g}");
        }
        foreach (var f in causes) Block(sb, C(Red + Bold, "ROOT CAUSE"), f, C);
        foreach (var f in contributing) Block(sb, C(Yellow + Bold, "CONTRIBUTING"), f, C);
        // Only a model's text is shown here; the template repeats what is printed above.
        if (r.Narration is { Source: not Reasoning.NarrationSource.Template } n)
            sb.AppendLine().AppendLine(C(Bold, "In plain words") + C(Dim, $"  (written by {n.ModelId}, checked against the evidence)")).AppendLine("  " + n.Narrative);

        sb.AppendLine().Append($"Run  {r.RunId}   ·   exit code {r.ExitCode} ({Describe(r.ExitCode)})");
        return Ascii(sb.AppendLine().ToString(), ansi);
    }

    private static void Block(StringBuilder sb, string label, Finding f, Func<string, string, string> c)
    {
        sb.AppendLine($"{label}  {f.Title}   {c(Dim, $"[{f.RuleId} · confidence {f.Confidence}/5]")}");
        foreach (var i in f.Evidence)
            sb.AppendLine($"  • {Short(i.Metric)}: {Num(i.Value)} (threshold {Num(i.Threshold)}) — {i.Source}");
    }

    private static string Ascii(string s, bool unicodeOk) => unicodeOk ? s : s
        .Replace("·", "|").Replace("•", "*").Replace("—", "-").Replace("≥", ">=").Replace("✓", "+").Replace("…", "...");

    private static string Short(string metric) => metric.Split('\\').LastOrDefault(s => s.Length > 0) ?? metric;
    private static string Num(double v) => v.ToString(v % 1 == 0 ? "#,0" : "#,0.0#", CultureInfo.InvariantCulture);
    private static string Fmt(TimeSpan? t) => t is null ? "" : t.Value.TotalSeconds >= 60
        ? $"{(int)t.Value.TotalMinutes}m {t.Value.Seconds:00}s" : $"{t.Value.TotalSeconds:0.0}s";

    public static string Describe(int exit) => exit switch
    {
        ExitCodes.Healthy => "healthy", ExitCodes.Finding => "finding", ExitCodes.Inconclusive => "inconclusive",
        ExitCodes.NeedsAdmin => "needs admin", ExitCodes.GateNotMet => "gate not met", ExitCodes.CaptureFailed => "capture failed",
        _ => "error",
    };
}
