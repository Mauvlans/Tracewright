using System.Text.Json;
using Tracewright.Core.Collectors;
using Tracewright.Core.Engine;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Rendering;
using Tracewright.Core.Report;
using Tracewright.Core.Rules;
using Tracewright.Core.Store;

namespace Tracewright.Core.Tests;

/// <summary>Regression tests for the independent M1 review (2026-12-14), one region per finding.</summary>
public class ReviewFixTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-review-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }

    private static string Raw(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "raw", name));
    private static Evidence Fixture(string name) =>
        JsonSerializer.Deserialize<Evidence>(File.ReadAllText(TestFiles.Fixture(name)), TracewrightJson.Options)!;
    private static Playbook Playbook => PlaybookLoader.Load(TestFiles.Content("playbooks", "network-slow.yaml"));
    private static RuleThresholds Thresholds => RuleThresholds.Load(TestFiles.Content("rules.yaml"));

    // #1 localized driverquery: use Win32_SystemDriver (State is always English)
    [Fact]
    public void ParseSystemDrivers_RunningOnly_PathsNormalized()
    {
        var d = InventoryParsers.ParseSystemDriversJson(Raw("systemdrivers.json"), @"C:\WINDOWS");
        Assert.Equal(new[] { "WdFilter", "npcap", "odd", "nopath" }, d.Select(x => x.Name));
        Assert.Equal(@"C:\WINDOWS\system32\drivers\wd\WdFilter.sys", d[0].Path);
        Assert.Equal(@"C:\WINDOWS\system32\DRIVERS\npcap.sys", d[1].Path);
        Assert.Equal(@"C:\Tools\odd.sys", d[2].Path);
        Assert.Equal("", d[3].Path);
    }

    [Theory]
    [InlineData(@"system32\drivers\x.sys", @"C:\Windows\system32\drivers\x.sys")]
    [InlineData(@"\SystemRoot\System32\x.sys", @"C:\Windows\System32\x.sys")]
    [InlineData(@"%SystemRoot%\System32\x.sys", @"C:\Windows\System32\x.sys")]
    [InlineData(@"\??\D:\x.sys", @"D:\x.sys")]
    [InlineData(@"""C:\Program Files\V\x.sys""", @"C:\Program Files\V\x.sys")]
    public void NormalizeDriverPath(string raw, string expected) =>
        Assert.Equal(expected, InventoryParsers.NormalizeDriverPath(raw, @"C:\Windows"));

    [Fact]
    public void ParseSystemDrivers_UnexpectedShape_Throws() =>
        Assert.Throws<InvalidDataException>(() => InventoryParsers.ParseSystemDriversJson("[{\"Foo\":1}]", @"C:\Windows"));

    // #2 missing evidence must be inconclusive, never "healthy"
    [Fact]
    public void Gaps_UnmatchedPhysicalAdapter_AndMissingCounterSet()
    {
        var e = Fixture("healthy-desktop");
        e = e with
        {
            Counters = e.Counters.Where(c => c.Name != CounterNames.Retransmits).ToArray(),
            Inventory = e.Inventory with { Adapters = [.. e.Inventory.Adapters, new AdapterInfo("Ethernet 3", "Contoso 10G NIC", true, true, 1)] },
        };
        var gaps = EvidenceGaps.Find(Playbook, e.Counters, e.Inventory);
        Assert.Contains(gaps, g => g.Contains(@"TCPv4\Segments Retransmitted/sec"));
        Assert.Contains(gaps, g => g.Contains("Ethernet 3"));
        Assert.DoesNotContain(gaps, g => g.Contains("Default Switch")); // virtual adapters are not required
    }

    [Fact]
    public void Gaps_HealthyFixture_None() =>
        Assert.Empty(EvidenceGaps.Find(Playbook, Fixture("healthy-desktop").Counters, Fixture("healthy-desktop").Inventory));

    [Fact]
    public void Gaps_InventorySectionUnavailable_IsGap()
    {
        var e = Fixture("healthy-desktop");
        var inv = e.Inventory with { Unavailable = new Dictionary<string, string> { ["drivers"] = "boom" } };
        Assert.Contains(EvidenceGaps.Find(Playbook, e.Counters, inv), g => g.Contains("drivers"));
    }

    [Theory]
    [InlineData(new[] { "Cause" }, true, 10)]
    [InlineData(new string[0], true, 20)]
    [InlineData(new string[0], false, 0)]
    public void ExitCodes_GapsMakeHealthyInconclusive(string[] kinds, bool gaps, int expected) =>
        Assert.Equal(expected, ExitCodes.From(kinds.Select(k => new Finding("X", "t", Enum.Parse<FindingKind>(k), 3, [])).ToArray(),
            preGate: false, hasGaps: gaps));

    [Fact]
    public void Render_Gaps_SaysInconclusiveNotHealthy()
    {
        var e = Fixture("healthy-desktop") with { Gaps = ["counter missing: X"] };
        var r = ReportDocument.Create("r-1", new DiagnoseRequest("network-slow", "quick"), Playbook, e, [], 20, 15);
        var text = TextRenderer.RenderSummary(r, ansi: false);
        Assert.DoesNotContain("No problems found", text);
        Assert.Contains("Inconclusive", text);
        Assert.Contains("counter missing: X", text);
    }

    [Fact]
    public void PerfMonInstanceName_BackslashBecomesUnderscore() =>
        Assert.Equal("A_B [x]", PerfMonInstanceName.Normalize(@"A\B (x)"));

    // #6 exit-code mapping for failures
    [Fact]
    public void ExitCodes_ForException()
    {
        Assert.Equal(50, ExitCodes.ForException(new CaptureFailedException("no counters")));
        Assert.Equal(1, ExitCodes.ForException(new InvalidOperationException("unknown rule")));
        Assert.Equal(1, ExitCodes.ForException(new InvalidDataException("bad yaml")));
        Assert.Equal(1, ExitCodes.ForException(new ArgumentException("bad symptom")));
    }

    [Fact]
    public void ErrorDocument_IsJsonWithExitCode()
    {
        using var doc = JsonDocument.Parse(ErrorDocument.Serialize(new CaptureFailedException("no counters")));
        Assert.Equal(50, doc.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal("no counters", doc.RootElement.GetProperty("error").GetString());
    }

    // #8 CPU-001 must count ISR as well as DPC
    [Fact]
    public void Cpu001_DpcPlusIsr_Fires()
    {
        var e = Fixture("healthy-desktop");
        e = e with
        {
            Counters = [.. e.Counters.Where(c => !((c.Name == CounterNames.Dpc || c.Name == CounterNames.Isr) && c.Instance == "0,0")),
                new CounterSeries(CounterNames.Dpc, "0,0", 6, 7, 8, 60),
                new CounterSeries(CounterNames.Isr, "0,0", 6, 7, 8, 60)],
        };
        var f = new Cpu001DpcHog().Evaluate(e, Thresholds);
        Assert.NotNull(f);
        Assert.Equal(12, f!.Evidence.Sum(i => i.Value));
    }

    [Fact]
    public void Playbook_DoesNotSampleCumulativeDiscardedCounter() =>
        Assert.DoesNotContain(Playbook.Counters, c => c.Path.Contains("Discarded"));

    // #9 run-folder claim is atomic; Delete swallows access errors
    [Fact]
    public void RunStore_SameSecond_DistinctFolders_EvenIfDirPreexists()
    {
        var store = new RunStore(root);
        var now = new DateTimeOffset(2026, 12, 14, 1, 2, 3, TimeSpan.Zero);
        Directory.CreateDirectory(Path.Combine(root, "r-20261214-010203")); // another process created it, not yet claimed
        var a = store.Create(now);
        var b = store.Create(now);
        Assert.NotEqual(a, b);
        Assert.True(File.Exists(Path.Combine(a, ".claim")) && File.Exists(Path.Combine(b, ".claim")));
    }

    [Fact]
    public void RunStore_SecureRootHook_RunsBeforeCreate()
    {
        string? secured = null;
        new RunStore(root, p => secured = p).Create(DateTimeOffset.Now);
        Assert.Equal(root, secured);
    }

    // #10 gate minutes carried into the report, not hard-coded
    [Fact]
    public void Report_CarriesGateMinutes()
    {
        var e = Fixture("pre-gate-storm");
        var r = ReportDocument.Create("r-1", new DiagnoseRequest("network-slow", "quick"), Playbook, e, [], 40, 30);
        Assert.Equal(30, r.Machine.GateMinutes);
        Assert.Contains("< 30 min", TextRenderer.RenderSummary(r, ansi: false));
    }

    // #5 uptime gate measures from the later of boot and last resume
    [Fact]
    public void EffectiveUptime_UsesLatestResume()
    {
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var boot = now.AddDays(-5);
        Assert.Equal(TimeSpan.FromMinutes(3), EffectiveUptime.Compute(now, boot, [now.AddDays(-2), now.AddMinutes(-3)]));
        Assert.Equal(TimeSpan.FromDays(5), EffectiveUptime.Compute(now, boot, []));
        Assert.Equal(TimeSpan.FromDays(5), EffectiveUptime.Compute(now, boot, [now.AddMinutes(5)])); // future/skewed ignored
    }
}
