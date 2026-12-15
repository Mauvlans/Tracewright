using System.Text.Json;
using Tracewright.Core.Engine;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Rendering;
using Tracewright.Core.Report;
using Tracewright.Core.Rules;

namespace Tracewright.Core.Tests;

public class TextRendererTests
{
    private static ReportDocument Report(string fixture)
    {
        var e = JsonSerializer.Deserialize<Evidence>(File.ReadAllText(TestFiles.Fixture(fixture)), TracewrightJson.Options)!;
        var p = PlaybookLoader.Load(TestFiles.Content("playbooks", "network-slow.yaml"));
        var f = RuleCatalog.CreateEngine().Run(e, p, RuleThresholds.Load(TestFiles.Content("rules.yaml")));
        return ReportDocument.Create("r-20261130-024100", new DiagnoseRequest("network-slow", "quick"), p, e, f,
            ExitCodes.From(f, e.PreGate), 15);
    }

    [Fact]
    public void Render_NovStorm_ContainsRootCauseBlockAndExit10()
    {
        var text = TextRenderer.RenderSummary(Report("nov-storm"), ansi: false);
        Assert.Contains("ROOT CAUSE", text);
        Assert.Contains("Non-unicast storm on Ethernet", text);
        Assert.Contains("4,812", text);
        Assert.Contains("CONTRIBUTING", text);
        Assert.Contains("r-20261130-024100", text);
        Assert.Contains("exit code 10 (finding)", text);
    }

    [Fact]
    public void Render_Healthy_SaysNoFinding()
    {
        var text = TextRenderer.RenderSummary(Report("healthy-desktop"), ansi: false);
        Assert.DoesNotContain("ROOT CAUSE", text);
        Assert.Contains("No problems found", text);
        Assert.Contains("exit code 0 (healthy)", text);
    }

    [Fact] // measured: Windows PowerShell 5.1 decodes captured native output as OEM, mangling ✓ · • — (Intune/RMM path)
    public void Render_Redirected_IsPureAscii()
    {
        var text = TextRenderer.RenderSummary(Report("nov-storm"), ansi: false) +
            TextRenderer.RenderEvent(new RunEvent(RunEventKind.StepEnd, "a · b", null, TimeSpan.Zero), false);
        Assert.All(text, c => Assert.True(c < 128, $"non-ASCII U+{(int)c:X4}"));
    }

    [Fact]
    public void Render_PreGate_WarnsAboutGate()
    {
        var text = TextRenderer.RenderSummary(Report("pre-gate-storm"), ansi: false);
        Assert.Contains("uptime gate", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Render_NoAnsiWhenRedirected()
    {
        // Ordinal: under ICU culture comparison ESC is ignorable, so "\u001b[" would match any "[".
        Assert.DoesNotContain('\u001b', TextRenderer.RenderSummary(Report("nov-storm"), ansi: false));
        Assert.Contains('\u001b', TextRenderer.RenderSummary(Report("nov-storm"), ansi: true));
        Assert.DoesNotContain('\u001b', TextRenderer.RenderEvent(new RunEvent(RunEventKind.StepEnd, "x", null, TimeSpan.FromSeconds(1)), false)!);
    }

    [Fact]
    public void RenderEvent_StepEndWarning_UsesBang_TicksAreSilent()
    {
        Assert.StartsWith(" ! ", TextRenderer.RenderEvent(new RunEvent(RunEventKind.StepEnd, "x", null, TimeSpan.Zero, true), false));
        Assert.Contains('✓', TextRenderer.RenderEvent(new RunEvent(RunEventKind.StepEnd, "x", null, TimeSpan.Zero), true)!); // colour-wrapped
        Assert.StartsWith(" + ", TextRenderer.RenderEvent(new RunEvent(RunEventKind.StepEnd, "x", null, TimeSpan.Zero), false));
        Assert.Null(TextRenderer.RenderEvent(new RunEvent(RunEventKind.Tick, "x"), false));
    }
}
