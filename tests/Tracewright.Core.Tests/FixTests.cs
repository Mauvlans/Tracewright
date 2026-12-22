using System.Text.Json;
using Tracewright.Core.Fixes;
using Tracewright.Core.Model;

namespace Tracewright.Core.Tests;

public class FixTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("tw-fix-").FullName;
    public void Dispose() => Directory.Delete(dir, true);

    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 9, 0, 0, TimeSpan.FromHours(-7));
    private static Evidence Fixture(string name) =>
        JsonSerializer.Deserialize<Evidence>(File.ReadAllText(TestFiles.Fixture(name)), TracewrightJson.Options)!;

    /// <summary>In-memory setting, like an adapter's RSS flag. Can be told to lie (tool says OK, nothing changes) or throw.</summary>
    private sealed class FakeRss : IFixAction
    {
        public bool Enabled;
        public bool Lie, Throw, ThrowOnRestore;
        public int Applies;
        public string Id => FixCatalog.RssEnable;
        public Task<FixState> ReadAsync(IReadOnlyDictionary<string, string> t, CancellationToken ct) =>
            t["adapter"] == "Ethernet" ? Task.FromResult(FixState.Of(("enabled", Enabled.ToString()))) : throw new FixException("No such adapter.");
        public bool IsApplied(FixState s) => s.Values["enabled"] == "True";
        public Task ApplyAsync(IReadOnlyDictionary<string, string> t, CancellationToken ct)
        {
            Applies++;
            if (Throw) throw new InvalidOperationException("Enable-NetAdapterRss failed");
            if (!Lie) Enabled = true;
            return Task.CompletedTask;
        }
        public Task RestoreAsync(IReadOnlyDictionary<string, string> t, FixState before, CancellationToken ct)
        {
            if (ThrowOnRestore) throw new InvalidOperationException("restore failed");
            Enabled = before.Values["enabled"] == "True";
            return Task.CompletedTask;
        }
    }

    private static FixProposal Rss(string adapter = "Ethernet") =>
        new($"rss-enable:{adapter}", "NET-004", "Turn on RSS", "why", FixRisk.Low, FixCatalog.RssEnable,
            new Dictionary<string, string> { ["adapter"] = adapter }, ResetsNetwork: true);

    [Fact]
    public async Task Apply_ReadBack_Journal_ThenRevert_RestoresExactly()
    {
        var rss = new FakeRss();
        var engine = new FixEngine([rss]);
        var e = await engine.ApplyAsync(dir, Rss(), confirmed: true, () => T0, default);
        Assert.Equal(FixStatus.Applied, e.Status);
        Assert.True(rss.Enabled);
        Assert.Equal("False", FixEngine.ReadJournal(dir).Single().Before.Values["enabled"]);

        var r = await engine.RevertAsync(dir, e.FixId, () => T0.AddMinutes(20), default);
        Assert.Equal(FixStatus.Reverted, r.Status);
        Assert.False(rss.Enabled);
        Assert.Equal(FixStatus.Reverted, FixEngine.ReadJournal(dir).Single().Status);
    }

    [Fact]
    public async Task NotConfirmed_OrProposeOnly_NeverTouchesAnything()
    {
        var rss = new FakeRss();
        var engine = new FixEngine([rss]);
        await Assert.ThrowsAsync<FixException>(() => engine.ApplyAsync(dir, Rss(), confirmed: false, () => T0, default));
        var vendor = new FixProposal("vendor-update:x.sys", "CPU-001", "Update", "why", FixRisk.Low, null, new Dictionary<string, string>());
        await Assert.ThrowsAsync<FixException>(() => engine.ApplyAsync(dir, vendor, confirmed: true, () => T0, default));
        Assert.Equal(0, rss.Applies);
        Assert.Empty(FixEngine.ReadJournal(dir));
    }

    [Fact]
    public async Task ToolSaysOk_ButSettingUnchanged_IsReportedAsFailed_NotApplied()
    {
        var rss = new FakeRss { Lie = true };
        var e = await new FixEngine([rss]).ApplyAsync(dir, Rss(), true, () => T0, default);
        Assert.Equal(FixStatus.ApplyFailed, e.Status);
        Assert.Contains("read-back", e.Error);
    }

    [Fact]
    public async Task ApplyThrows_StateRestored_AndJournalKeepsBackup()
    {
        var rss = new FakeRss { Throw = true };
        var e = await new FixEngine([rss]).ApplyAsync(dir, Rss(), true, () => T0, default);
        Assert.Equal(FixStatus.ApplyFailed, e.Status);
        Assert.False(rss.Enabled);
        Assert.Equal("False", FixEngine.ReadJournal(dir).Single().Before.Values["enabled"]);
    }

    [Fact]
    public async Task AlreadyApplied_Twice_And_UnknownTarget_AreRefused()
    {
        var rss = new FakeRss { Enabled = true };
        var engine = new FixEngine([rss]);
        await Assert.ThrowsAsync<FixException>(() => engine.ApplyAsync(dir, Rss(), true, () => T0, default)); // nothing to do
        rss.Enabled = false;
        await engine.ApplyAsync(dir, Rss(), true, () => T0, default);
        await Assert.ThrowsAsync<FixException>(() => engine.ApplyAsync(dir, Rss(), true, () => T0, default)); // already applied
        await Assert.ThrowsAsync<FixException>(() => engine.ApplyAsync(dir, Rss("Wi-Fi 9"), true, () => T0, default));
        Assert.Equal(1, rss.Applies);
    }

    [Fact]
    public async Task RevertFails_IsRecorded_AndCanBeRetried()
    {
        var rss = new FakeRss();
        var engine = new FixEngine([rss]);
        await engine.ApplyAsync(dir, Rss(), true, () => T0, default);
        rss.ThrowOnRestore = true;
        Assert.Equal(FixStatus.RevertFailed, (await engine.RevertAsync(dir, "rss-enable:Ethernet", () => T0, default)).Status);
        rss.ThrowOnRestore = false;
        Assert.Equal(FixStatus.Reverted, (await engine.RevertAsync(dir, "rss-enable:Ethernet", () => T0, default)).Status);
    }

    // ---------- catalog ----------
    [Fact]
    public void Catalog_Net004_ProposesRssEnable_OnlyForAdaptersWithRssOff()
    {
        var e = Fixture("healthy-desktop");
        e = e with { Inventory = e.Inventory with { Adapters =
            [new AdapterInfo("Ethernet", "Intel", true, true, 1_000_000_000, "e1d.sys", RssEnabled: false),
             new AdapterInfo("Ethernet 2", "Intel", true, true, 1_000_000_000, "e1d.sys", RssEnabled: true, RssQueues: 4)] } };
        var f = new Finding("NET-004", "RSS off", FindingKind.Contributing, 3, [new("RSS", 0, 2, "x")], "Ethernet");
        var p = Assert.Single(FixCatalog.Propose(e, [f]));
        Assert.Equal("rss-enable:Ethernet", p.FixId);
        Assert.False(p.ProposeOnly);
        Assert.True(p.ResetsNetwork);
    }

    [Fact]
    public void Catalog_Net003_ProposesUnbindPerBoundAdapter_PlusVendorAction()
    {
        var e = Fixture("healthy-desktop");
        e = e with { Inventory = e.Inventory with
        {
            Adapters = [new AdapterInfo("Ethernet", "Intel", true, true, 1, "e1d.sys"), new AdapterInfo("vEthernet", "Hyper-V", true, false, 1)],
            Lwfs = [new LwfBinding("Ethernet", "contoso_vpnflt", "Contoso VPN filter", true), new LwfBinding("vEthernet", "contoso_vpnflt", "Contoso VPN filter", true)],
            Network = [new NetworkComponent("vpnflt.sys", NetRole.NdisFilter, "Contoso VPN filter", true)],
        } };
        var f = new Finding("NET-003", "filter", FindingKind.Cause, 3, [new("x", 9, 5, "t")], "vpnflt.sys");
        var p = FixCatalog.Propose(e, [f]);
        Assert.Equal(new[] { "ndis-filter-unbind:Ethernet:contoso_vpnflt", "vendor-update:vpnflt.sys" }, p.Select(x => x.FixId));
        Assert.Equal(FixRisk.Medium, p[0].Risk);
        Assert.True(p[1].ProposeOnly);
    }

    [Fact]
    public void Catalog_StormAndDrivers_AreProposeOnly()
    {
        var e = Fixture("nov-storm");
        var p = FixCatalog.Propose(e, [new("NET-001", "storm", FindingKind.Cause, 3, [new("x", 1, 1, "s")]),
                                       new("CPU-001", "hog", FindingKind.Contributing, 3, [new("x", 1, 1, "s")], "nvlddmkm.sys")]);
        Assert.All(p, x => Assert.True(x.ProposeOnly));
        Assert.Equal(new[] { "find-storm-source", "vendor-update:nvlddmkm.sys" }, p.Select(x => x.FixId));
    }

    [Fact]
    public async Task RunFixes_LoadsRunFolder_FindsOnlyProposedFixes_AndTracksLastApplied()
    {
        var e = Fixture("healthy-desktop");
        e = e with { Inventory = e.Inventory with { Adapters = [new AdapterInfo("Ethernet", "Intel", true, true, 1, "e1d.sys", RssEnabled: false)] } };
        var f = new Finding("NET-004", "RSS off", FindingKind.Contributing, 3, [new("RSS", 0, 2, "x")], "Ethernet");
        File.WriteAllText(Path.Combine(dir, "evidence.json"), JsonSerializer.Serialize(e, TracewrightJson.Options));
        File.WriteAllText(Path.Combine(dir, "findings.json"), JsonSerializer.Serialize(new[] { f }, TracewrightJson.Options));
        File.WriteAllText(Path.Combine(dir, "report.json"), """{"symptom":"network-slow","depth":"standard"}""");
        var rf = RunFixes.Load(dir);
        Assert.Equal(("network-slow", "standard"), (rf.Symptom, rf.Depth));
        Assert.Null(rf.LastAppliedAt);
        Assert.Throws<FixException>(() => rf.Find("ndis-filter-unbind:Ethernet:x"));  // not proposed by this run
        await new FixEngine([new FakeRss()]).ApplyAsync(dir, rf.Find("RSS-ENABLE:ethernet"), true, () => T0, default);
        Assert.Equal(T0, RunFixes.Load(dir).LastAppliedAt);
    }

    [Fact]
    public void Describe_StatesInPlainWords()
    {
        Assert.Equal("RSS off", FixCatalog.Describe(FixCatalog.RssEnable, FixState.Of(("enabled", "False"))));
        Assert.Equal("filter unbound", FixCatalog.Describe(FixCatalog.NdisFilterUnbind, FixState.Of(("bound", "False"))));
    }

    // ---------- verifier ----------
    private static Finding F(string id, double v, double threshold = 5) => new(id, id, FindingKind.Cause, 3, [new("m", v, threshold, "s")]);

    [Theory]
    [InlineData(20, null, VerifyVerdict.Fixed)]
    [InlineData(20, 12.0, VerifyVerdict.Improved)]
    [InlineData(20, 18.0, VerifyVerdict.NoChange)]
    [InlineData(20, 30.0, VerifyVerdict.Worse)]
    public void Verifier_Verdicts(double before, double? after, VerifyVerdict expected)
    {
        var a = after is { } v ? new[] { F("NET-004", v) } : [];
        Assert.Equal(expected, Verifier.Compare([F("NET-004", before)], a).Verdict);
    }

    [Fact]
    public void Verifier_AnyWorse_WinsOverFixed()
    {
        var r = Verifier.Compare([F("NET-004", 20), F("NET-005", 10)], [F("NET-005", 15)]);
        Assert.Equal(VerifyVerdict.Worse, r.Verdict);
    }

    [Fact] // origin-case lesson: never declare "fixed" before the gate
    public void Gate_BlocksBeforeUptimeAndBeforeFifteenMinutesSinceFix()
    {
        Assert.Contains("up 15 minutes", Verifier.GateBlock(TimeSpan.FromMinutes(5), T0, T0.AddMinutes(30), 15));
        Assert.Contains("after the fix", Verifier.GateBlock(TimeSpan.FromHours(3), T0, T0.AddMinutes(10), 15));
        Assert.Null(Verifier.GateBlock(TimeSpan.FromHours(3), T0, T0.AddMinutes(15), 15));
    }
}
