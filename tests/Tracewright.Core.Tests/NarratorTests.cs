using System.Text.Json;
using System.Text.Json.Nodes;
using Tracewright.Core.Engine;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Reasoning;
using Tracewright.Core.Report;
using Tracewright.Core.Rules;

namespace Tracewright.Core.Tests;

public class NarratorTests
{
    private static ReportDocument Report(string fixture)
    {
        var e = JsonSerializer.Deserialize<Evidence>(File.ReadAllText(TestFiles.Fixture(fixture)), TracewrightJson.Options)!;
        var p = PlaybookLoader.Load(TestFiles.Content("playbooks", "network-slow.yaml"));
        var t = RuleThresholds.Load(TestFiles.Content("rules.yaml"));
        var f = RuleCatalog.CreateEngine().Run(e, p, t);
        return ReportDocument.Create("r-test", new DiagnoseRequest("network-slow", "quick"), p, e, f,
            ExitCodes.From(f, e.PreGate || e.Uptime < TimeSpan.FromMinutes(t.Gate.Minutes), (e.Gaps ?? []).Count > 0), t.Gate.Minutes);
    }

    private sealed class FakeModel(params string[] replies) : INarrationModel
    {
        private int i;
        public List<string> Prompts { get; } = [];
        public string Id => "fake";
        public Task<string> CompleteJsonAsync(string system, string user, JsonObject schema, CancellationToken ct)
        {
            Prompts.Add(user);
            return Task.FromResult(replies[Math.Min(i++, replies.Length - 1)]);
        }
    }

    private static string Reply(string ids, string text) => JsonSerializer.Serialize(new { findingIds = ids.Split(',', StringSplitOptions.RemoveEmptyEntries), narrative = text });

    [Fact]
    public async Task StormRun_TruthfulNarrative_IsAccepted()
    {
        var r = Report("nov-storm");
        var nu = r.Findings.Single(f => f.RuleId == "NET-001").Evidence[0].Value;
        var text = $"Your network adapter is receiving about {nu:0} broadcast and multicast packets per second, far above the 1000 limit. " +
                   "Another device on the network is flooding it, so this PC spends its time on that traffic. Find and fix the flooding device.";
        var ids = string.Join(",", r.Findings.Select(f => f.RuleId));
        var n = await new Narrator(new FakeModel(Reply(ids, text)), "sys").NarrateAsync(r, default);
        Assert.Equal(NarrationSource.Model, n.Source);
        Assert.Empty(n.Rejections);
    }

    [Fact]
    public async Task InventedNumber_IsRejected_RetriedWithReasons_ThenAccepted()
    {
        var r = Report("nov-storm");
        var bad = Reply("NET-001", "Your adapter received 98765 broadcast packets per second and your CPU was 87.5% busy from it, which slows everything.");
        var nu = r.Findings.Single(f => f.RuleId == "NET-001").Evidence[0].Value;
        var good = Reply(string.Join(",", r.Findings.Select(f => f.RuleId)), $"Your adapter received about {nu:0} broadcast and multicast packets per second, above the 1000 limit, so another device is flooding the network.");
        var m = new FakeModel(bad, good);
        var n = await new Narrator(m, "sys").NarrateAsync(r, default);
        Assert.Equal(NarrationSource.ModelAfterRetry, n.Source);
        Assert.Contains(n.Rejections, x => x.Contains("98765"));
        Assert.Contains(n.Rejections, x => x.Contains("87.5"));
        Assert.Contains("98765", m.Prompts[1]); // the retry tells the model what was wrong
    }

    [Fact]
    public async Task InventedDriverOrFinding_OrMissingCause_FallsBackToTemplate()
    {
        var r = Report("nov-storm");
        var m = new FakeModel(
            Reply("NET-001,NET-002", "The storm is handled badly by vpnflt.sys, a VPN driver on this PC, which makes the network slow for you."),
            Reply("", "Something on your network is slowing this PC down; it may be a driver or the router, hard to say for sure."));
        var n = await new Narrator(m, "sys").NarrateAsync(r, default);
        Assert.Equal(NarrationSource.Template, n.Source);
        Assert.Contains(n.Rejections, x => x.Contains("NET-002"));
        Assert.Contains(n.Rejections, x => x.Contains("vpnflt.sys"));
        Assert.Contains(n.Rejections, x => x.Contains("leaves out the cause NET-001"));
        Assert.StartsWith("Main cause", n.Narrative[(n.Narrative.IndexOf('.') + 2)..]);
    }

    [Fact]
    public async Task HealthyRun_BlamingSomething_IsRejected()
    {
        var r = Report("healthy-desktop");
        Assert.Empty(r.Findings);
        var n = await new Narrator(new FakeModel(
            Reply("", "No problem was found, but your slowness is probably caused by the Wi-Fi router being old and overloaded."),
            Reply("", "Tracewright checked broadcast traffic, interrupt time and retransmissions and found no problem for this symptom.")), "sys").NarrateAsync(r, default);
        Assert.Equal(NarrationSource.ModelAfterRetry, n.Source);
        Assert.Contains(n.Rejections, x => x.Contains("blames"));
    }

    [Fact]
    public async Task NoModel_Template_NeverThrows_AndGarbageReplyFallsBack()
    {
        var r = Report("nov-storm");
        var none = await new Narrator(null, "sys").NarrateAsync(r, default);
        Assert.Equal(NarrationSource.Template, none.Source);
        Assert.Contains("Main cause", none.Narrative);
        var garbage = await new Narrator(new FakeModel("I think it is the network", "{not json"), "sys").NarrateAsync(r, default);
        Assert.Equal(NarrationSource.Template, garbage.Source);
        Assert.Equal(2, garbage.Rejections.Count);
    }

    [Theory] // phrasing the eval caught that numbers/names checks miss
    [InlineData("The PC had not been up long enough, so check again later.", "up long enough")]
    [InlineData("No problem was found. Restart the router to be safe.", "restart")]
    [InlineData("The check found no problem and preGate is false.", "preGate")]
    [InlineData("NET-001 did not fire, so there is no storm.", "NET-001")]
    [InlineData("A problem was found with the network adapter.", "claims a problem")]
    [InlineData("The network might be slow due to drivers like nvlddmkm.sys.", "blames")]
    [InlineData("The check was run recently, so run it again later.", "up long enough")]
    public void HealthyLongUptime_ContradictionsAdviceAndJargon_AreRejected(string text, string expected)
    {
        var facts = new NarrationFacts("network-slow", "No problems found", "Everything looks normal.", 5120.5, 15, false, [], [], [], 0);
        Assert.Contains(NarrationGuard.Check(text + " Everything Tracewright measured looked normal.", [], facts), p => p.Contains(expected, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(NarrationGuard.Check("The check found no problem for this symptom. Everything Tracewright measured looked normal.", [], facts));
    }

    [Fact]
    public void ProtocolNamesFromEvidence_AreNotJargon_ButContributingFindingsMustBeCovered()
    {
        var facts = new NarrationFacts("network-slow", "Inconclusive", "d", 120, 15, false,
            [new FactFinding("AI-001", "Contributing", "AI apps use 38% of CPU", "AI apps are competing", [new EvidenceItem("cpu", 38.2, 25, "x")])],
            [], [new FactSender("192.168.1.71", "mDNS", 1.2, 12.1)], 0);
        Assert.Empty(NarrationGuard.Check("AI apps are using about 38% of the CPU. Most broadcast traffic is mDNS from 192.168.1.71.", ["AI-001"], facts));
        Assert.Contains(NarrationGuard.Check("No clear cause was found; nothing on the network looked wrong today.", [], facts), p => p.Contains("contributing finding AI-001"));
    }

    [Theory]
    [InlineData("about 1,240 packets per second", true)]
    [InlineData("CPU 0 was 12.3% busy", true)]
    [InlineData("12.35%", false)]   // more precise than the fact: invented precision
    [InlineData("13 packets", true)]
    public void NumberTolerance_FollowsWrittenPrecision(string phrase, bool ok)
    {
        var facts = new NarrationFacts("network-slow", "Problem found", "d", 120, 15, false,
            [new FactFinding("NET-001", "Cause", "storm", "storm", [new EvidenceItem("pps", 1240.4, 1000, "PerfMon"), new EvidenceItem("cpu", 12.3, 10, "PerfMon"), new EvidenceItem("x", 12.9, 1, "s")])],
            [], [], 0);
        var problems = NarrationGuard.Check("The check measured " + phrase + " on this PC during the run window.", ["NET-001"], facts);
        Assert.Equal(ok, problems.Count == 0);
    }
}
