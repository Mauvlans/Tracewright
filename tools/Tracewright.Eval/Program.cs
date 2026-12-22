// Model eval (spec §12): the same golden cases through each candidate model, scored on guardrail pass rate, naming the
// right subject, and latency. Usage: Tracewright.Eval <endpoint> <model-id> <repo-root> <runs> [extra-json] [extra case dirs...]
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tracewright.Core;
using Tracewright.Core.Engine;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Reasoning;
using Tracewright.Core.Report;
using Tracewright.Core.Rules;
using Tracewright.Core.Trace;

var endpoint = new Uri(args[0].TrimEnd('/') + "/");
var modelId = args[1];
var root = args[2];
var runs = int.Parse(args[3]);
// Extra request fields (e.g. Qwen3 thinking off) come from TW_EXTRA: PowerShell 5.1 strips quotes from native args.
var extra = Environment.GetEnvironmentVariable("TW_EXTRA") is { Length: > 2 } x ? JsonNode.Parse(x)!.AsObject() : null;
var caseDirs = args.Skip(4).ToArray();

var content = Path.Combine(root, "content");
var p = PlaybookLoader.Load(Path.Combine(content, "playbooks", "network-slow.yaml"));
var t = RuleThresholds.Load(Path.Combine(content, "rules.yaml"));
Evidence Ev(string name) => JsonSerializer.Deserialize<Evidence>(File.ReadAllText(Path.Combine(root, "tests", "fixtures", name, "evidence.json")), TracewrightJson.Options)!;
ReportDocument FromRules(Evidence e)
{
    var f = RuleCatalog.CreateEngine().Run(e, p, t);
    return ReportDocument.Create("r-eval", new DiagnoseRequest("network-slow", "standard"), p, e, f,
        ExitCodes.From(f, e.PreGate || e.Uptime < TimeSpan.FromMinutes(t.Gate.Minutes), (e.Gaps ?? []).Count > 0), t.Gate.Minutes);
}
ReportDocument With(Evidence e, Finding[] f, TraceDigest? tr = null) =>
    ReportDocument.Create("r-eval", new DiagnoseRequest("network-slow", "standard"), p, e with { Trace = tr ?? e.Trace }, f,
        ExitCodes.From(f, false), t.Gate.Minutes) with { Trace = tr ?? e.Trace };

var healthy = Ev("healthy-desktop");
var storm = Ev("nov-storm");
var sources = new PacketSource[] { new("192.168.1.61", "aa:bb:cc:00:00:61", "SSDP", 4310, 92.4, 517200, new Dictionary<string, long> { ["SSDP"] = 517200 }) };
var cases = new List<(string Name, ReportDocument Report, string[] MustMention)>
{
    ("storm", FromRules(storm), ["broadcast|multicast|flood|storm"]),
    ("storm-with-source", FromRules(storm with { Trace = new TraceDigest(120, null, new PacketDigest(120, 560000, 518000, 4316.7, 35, sources), []) }), ["192.168.1.61"]),
    ("healthy", FromRules(healthy), ["no problem|nothing wrong|healthy|did not find|didn't find|found no"]),
    ("pre-gate", FromRules(Ev("pre-gate-storm")), ["minute|restart|again|later|up "]),
    ("wfp-addon", With(healthy, [new("NET-002", "Network add-on edrnet.sys (Fabrikam EDR) costs 9% of CPU 0 inspecting traffic", FindingKind.Cause, 3,
        [new("DPC/ISR time with edrnet.sys (Fabrikam EDR) on the stack, CPU 0", 9.1, 5, "Trace: WPR sampled stacks")], "edrnet.sys")]), ["edrnet.sys"]),
    ("filter-and-rss", With(healthy, [
        new("NET-003", "Network filter vpnflt.sys (Contoso VPN filter) costs 6.5% of CPU 0 on every packet", FindingKind.Cause, 3,
            [new("DPC/ISR time with vpnflt.sys (Contoso VPN filter) on the stack, CPU 0", 6.5, 5, "Trace: WPR sampled stacks")], "vpnflt.sys"),
        new("NET-004", "Receive-side scaling is off on Ethernet: network work lands on one CPU", FindingKind.Contributing, 3,
            [new("RSS on Ethernet (Intel I225-V): disabled", 0, 2, "Get-NetAdapterRss"), new("Busiest CPU DPC+ISR %", 8.2, 5, "PerfMon")], "Ethernet")]), ["vpnflt.sys", "RSS|receive-side|receive side|one CPU|one core|single core|single CPU"]),
    ("gpu-driver-hog", With(healthy, [new("CPU-001", "DPC/ISR hogging on CPU 0 by nvlddmkm.sys", FindingKind.Cause, 3,
        [new("% DPC Time + % Interrupt Time (CPU 0)", 14.2, 10, "PerfMon"), new("nvlddmkm.sys on DPC/ISR stacks, CPU 0", 11.8, 10, "Trace: WPR sampled stacks")], "nvlddmkm.sys")]), ["nvlddmkm.sys"]),
    ("ai-contention", With(healthy, [new("AI-001", "AI apps use 38% of CPU: Ollama", FindingKind.Contributing, 3,
        [new("AI workloads CPU % of the PC", 38.2, 25, "Process CPU time"), new("Ollama CPU %", 36.9, 25, "Process CPU time")], "Ollama")]), ["Ollama|AI"]),
};
foreach (var dir in caseDirs)
{
    var r = JsonSerializer.Deserialize<ReportDocument>(File.ReadAllText(Path.Combine(dir, "report.json")), TracewrightJson.Options)!;
    cases.Add(("real-" + Path.GetFileName(dir), r with { Gaps = r.Gaps ?? [], Findings = r.Findings ?? [] }, r.Findings is { Count: > 0 } ? [] : ["no problem|nothing wrong|healthy|did not find|didn't find|found no"]));
}

var prompt = File.ReadAllText(Path.Combine(content, "prompts", Environment.GetEnvironmentVariable("TW_PROMPT") ?? "narrate-v2.md"));
using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
var model = new OpenAiCompatModel(http, endpoint, modelId, extra);
var narrator = new Narrator(model, prompt);
var rows = new List<object>();
foreach (var (name, report, must) in cases)
    for (var i = 0; i < runs; i++)
    {
        var n = await narrator.NarrateAsync(report, CancellationToken.None);
        var mentions = must.All(m => m.Split('|').Any(alt => n.Narrative.Contains(alt, StringComparison.OrdinalIgnoreCase)));
        rows.Add(new { model = modelId, @case = name, run = i, source = n.Source.ToString(), mentions = n.Source != NarrationSource.Template && mentions,
            seconds = Math.Round(n.Elapsed.TotalSeconds, 2), n.Rejections, n.Narrative });
        Console.Error.WriteLine($"{modelId} {name} #{i}: {n.Source} {n.Elapsed.TotalSeconds:0.0}s mentions={mentions} {string.Join(" | ", n.Rejections.Take(3))}");
    }
Console.WriteLine(JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = false }));
