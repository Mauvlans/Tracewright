using Tracewright.Core.Report;
using Tracewright.Core.Reasoning;
using Tracewright.Core.Fixes;
using System.CommandLine;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Tracewright.Core;
using Tracewright.Core.Engine;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Rendering;
using Tracewright.Core.Rules;
using Tracewright.Core.Store;
using Tracewright.Windows;

var contentDir = Path.Combine(AppContext.BaseDirectory, "content");
// Colour + Unicode only on a real console that accepted VT mode; otherwise ASCII (PS 5.1 / RMM capture).
var ansi = !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null && ConsoleMode.TryEnableVt();
var previousEncoding = Console.OutputEncoding;
if (ansi) Console.OutputEncoding = Encoding.UTF8; // restored on exit so the parent console's code page is untouched

var json = new Option<bool>("--json", "Print one JSON document on stdout; progress goes to stderr.");
var nonInteractive = new Option<bool>("--non-interactive", "Never prompt (for SYSTEM / Intune / RMM).");

// tw inventory
var layer = new Option<string?>("--layer", "minifilter | ndis | wfp | drivers | adapters").FromAmong("minifilter", "ndis", "wfp", "drivers", "adapters");
var thirdParty = new Option<bool>("--third-party", "Only non-Microsoft drivers.");
var inventory = new Command("inventory", "List drivers, minifilters, NDIS filters and adapters.") { layer, thirdParty, json };
inventory.SetHandler(async ctx =>
{
    if (!RequireAdmin(ctx)) return;
    var snap = await new WindowsInventoryCollector().CollectAsync(ctx.GetCancellationToken());
    var l = ctx.ParseResult.GetValueForOption(layer);
    var tp = ctx.ParseResult.GetValueForOption(thirdParty);
    var drivers = snap.Drivers.Where(d => !tp || d.ThirdParty).ToArray();
    object view = l switch
    {
        "minifilter" => snap.MiniFilters, "ndis" => snap.Lwfs, "wfp" => (object)(snap.Network ?? []), "drivers" => drivers, "adapters" => snap.Adapters,
        _ => snap with { Drivers = drivers },
    };
    if (ctx.ParseResult.GetValueForOption(json))
        Console.Out.WriteLine(JsonSerializer.Serialize(view, view.GetType(), TracewrightJson.Options));
    else
        PrintInventory(snap, drivers, l);
    ctx.ExitCode = ExitCodes.Healthy;
});

// tw diagnose
var symptom = new Option<string>("--symptom", "Symptom / playbook id (see: tw playbooks list).") { IsRequired = true };
var depth = new Option<string>("--depth", () => "quick", "quick (counters only) | standard (adds a kernel + packet trace)").FromAmong("quick", "standard");
var keepTrace = new Option<bool>("--keep-trace", "Keep the raw trace files (kernel.etl, packets.etl, packets.pcapng) in the run folder.");
var diagnose = new Command("diagnose", "Collect evidence for a symptom and report root cause. Never changes the system.")
    { symptom, depth, json, nonInteractive, keepTrace };
diagnose.SetHandler(async ctx =>
{
    if (!RequireAdmin(ctx)) return;
    var asJson = ctx.ParseResult.GetValueForOption(json);
    var log = asJson ? Console.Error : Console.Out;
    var logAnsi = !asJson && ansi; // --json: plain progress on stderr (VT was only negotiated for stdout)
    var orchestrator = new DiagnoseOrchestrator(new WindowsInventoryCollector(), new PdhCounterSampler(),
        new WindowsUptimeProvider(), RuleCatalog.CreateEngine(), new RunStore(RunStore.DefaultRoot, SecureDirectory.Ensure), contentDir,
        new WindowsAiCollector(Path.Combine(contentDir, "ai-catalog.yaml")), new WindowsTraceCollector(contentDir), Narration(), new WindowsProcessCpuCollector(), new WindowsRemoteDisplayCollector());
    if (await WindowsTraceCollector.CleanupOrphansAsync(ctx.GetCancellationToken()))
        log.WriteLine("Stopped a trace left running by an earlier Tracewright run that was killed.");
    var sep = logAnsi ? "  ·  " : "  |  ";
    log.WriteLine($"Tracewright {typeof(DiagnoseOrchestrator).Assembly.GetName().Version?.ToString(3)}{sep}{Environment.MachineName}{sep}admin {(logAnsi ? "✓" : "ok")}");
    log.WriteLine();
    var progress = new SyncProgress<RunEvent>(e =>
    {
        if (e.Kind == RunEventKind.StepStart) { if (!asJson && ansi) Console.Write($" … {e.Message}\r"); return; }
        var line = TextRenderer.RenderEvent(e, logAnsi);
        if (line is not null) log.WriteLine(line);
    });
    try
    {
        var result = await orchestrator.RunAsync(
            new DiagnoseRequest(ctx.ParseResult.GetValueForOption(symptom)!, ctx.ParseResult.GetValueForOption(depth)!,
                ctx.ParseResult.GetValueForOption(keepTrace)),
            progress, ctx.GetCancellationToken());
        if (asJson) Console.Out.WriteLine(JsonSerializer.Serialize(result.Report, TracewrightJson.Options));
        else Console.Out.Write(TextRenderer.RenderSummary(result.Report, ansi));
        ctx.ExitCode = result.ExitCode;
    }
    catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); ctx.ExitCode = ExitCodes.Error; }
    catch (Exception ex)
    {
        // CaptureFailedException → 50; everything else (bad content, bad args, IO) → 1. --json always gets a document.
        Console.Error.WriteLine(ex is CaptureFailedException ? $"Capture failed: {ex.Message}" : $"Error: {ex.Message}");
        if (asJson) Console.Out.WriteLine(ErrorDocument.Serialize(ex));
        ctx.ExitCode = ExitCodes.ForException(ex);
    }
});

// tw analyze
var runArg = new Argument<string?>("run", () => null, "A run folder (re-evaluates its evidence.json with the current rules).");
var etlOpt = new Option<string?>("--etl", "Digest a WPR kernel trace (DPC/ISR) captured elsewhere.");
var pcapOpt = new Option<string?>("--pcapng", "Digest a packet capture (pcapng, e.g. from pktmon etl2pcap).");
var windowOpt = new Option<double>("--seconds", () => 0, "Capture length for --pcapng rates (default: from the ETL, else 60).");
var analyze = new Command("analyze", "Run the rules on saved evidence or on trace files captured elsewhere.") { runArg, etlOpt, pcapOpt, windowOpt, json };
analyze.SetHandler(ctx =>
{
    var asJson = ctx.ParseResult.GetValueForOption(json);
    try
    {
        var thresholds = RuleThresholds.Load(Path.Combine(contentDir, "rules.yaml"));
        var playbook = PlaybookLoader.Load(Path.Combine(contentDir, "playbooks", "network-slow.yaml"));
        Evidence evidence;
        if (ctx.ParseResult.GetValueForArgument(runArg) is { } run)
            evidence = JsonSerializer.Deserialize<Evidence>(File.ReadAllText(Path.Combine(run, "evidence.json")), TracewrightJson.Options)
                ?? throw new InvalidDataException("evidence.json is empty.");
        else
        {
            var etl = ctx.ParseResult.GetValueForOption(etlOpt);
            var pcap = ctx.ParseResult.GetValueForOption(pcapOpt);
            if (etl is null && pcap is null) throw new ArgumentException("Give a run folder, --etl, or --pcapng.");
            var all = etl is null ? ((Tracewright.Core.Trace.DpcIsrDigest, Tracewright.Core.Trace.DpcStackDigest?, Tracewright.Core.Trace.DpcStackDigest?)?)null : EtlDpcIsrReader.ReadAll(etl);
            var dpc = all?.Item1;
            var secs = ctx.ParseResult.GetValueForOption(windowOpt) is > 0 and var s ? s : dpc?.WindowSeconds ?? 60;
            Tracewright.Core.Trace.PacketDigest? packets = null;
            if (pcap is not null) { using var fs = File.OpenRead(pcap); var pst = new Tracewright.Core.Trace.PcapngStats(); packets = Tracewright.Core.Trace.PacketDigest.FromFrames(Tracewright.Core.Trace.PcapngReader.ReadFrames(fs, pst), secs);
                Console.WriteLine($"pcapng: {pst.EthernetFrames:N0} Ethernet, {pst.WifiFramesConverted:N0} Wi-Fi converted ({pst.WifiDuplicatesDropped:N0} duplicates dropped), " +
                    string.Join(", ", pst.SkippedByLinkType.Select(kv => $"{kv.Value:N0} skipped on {Tracewright.Core.Trace.PcapngReader.LinkName(kv.Key)} ({kv.Key})")) ); }
            evidence = new Evidence("2", DateTimeOffset.Now, TimeSpan.FromDays(1), false, [],
                new InventorySnapshot([], [], [], [], new Dictionary<string, string>()), [], null,
                new Tracewright.Core.Trace.TraceDigest(secs, dpc, packets, dpc?.Notes ?? [], all?.Item2, all?.Item3));
        }
        var findings = RuleCatalog.CreateEngine().Run(evidence, playbook, thresholds);
        var exit = ExitCodes.From(findings, evidence.PreGate, evidence.Gaps is { Count: > 0 });
        if (asJson) Console.Out.WriteLine(JsonSerializer.Serialize(new { exitCode = exit, findings, trace = evidence.Trace }, TracewrightJson.Options));
        else
        {
            if (evidence.Trace?.DpcIsr is { } d)
            {
                Console.WriteLine($"DPC/ISR over {d.WindowSeconds:0} s, {d.LogicalCpus} CPUs (busiest CPU {d.TotalDpcIsrPercentWorstCpu:0.##}% in DPC/ISR):");
                foreach (var x in d.Drivers) Console.WriteLine($"  {x.Module,-28} CPU {x.WorstCpu,-3} {x.WorstCpuPercent,6:0.##}%  machine {x.MachinePercent,5:0.##}%  DPC {x.DpcMs,9:0.#} ms  ISR {x.IsrMs,8:0.#} ms  longest {x.LongestUs,7:0} us");
            }
            if (evidence.Trace?.DpcStacks is { } st)
            {
                Console.WriteLine($"Sampled stacks: {st.DpcIsrSamples} of {st.TotalSamples} CPU samples were in DPC/ISR. Modules on those stacks:");
                foreach (var m in st.Modules) Console.WriteLine($"  {m.Module,-28} on {m.InclusivePercentOfDpcIsr,5:0.#}% of DPC/ISR stacks  self {m.SelfSamples,7}  CPU {m.WorstCpu,-3} {m.WorstCpuPercent,6:0.##}%");
            }
            if (evidence.Trace?.Packets is { } pk)
            {
                Console.WriteLine($"Packets: {pk.NonUnicastPps:0.#} non-unicast/s, {pk.UnicastPps:0.#} unicast/s over {pk.WindowSeconds:0} s");
                foreach (var x in pk.Sources) Console.WriteLine($"  {x.Source,-40} {x.Protocol,-14} {x.Pps,8:0.#}/s  {x.SharePercent,5:0.#}%");
            }
            foreach (var f in findings)
            {
                Console.WriteLine($"{f.RuleId}  {f.Title}  [{f.Kind}, confidence {f.Confidence}]");
                foreach (var i in f.Evidence) Console.WriteLine($"    {i.Metric}: {i.Value:0.##} (threshold {i.Threshold:0.##}) - {i.Source}");
            }
            if (findings.Count == 0) Console.WriteLine("No findings.");
        }
        ctx.ExitCode = exit;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Error: {ex.Message}");
        if (asJson) Console.Out.WriteLine(ErrorDocument.Serialize(ex));
        ctx.ExitCode = ExitCodes.ForException(ex);
    }
});

// tw ai
var aiSeconds = new Option<int>("--seconds", () => 10, "Measurement window in seconds.");
var noCloud = new Option<bool>("--no-cloud", "Don't look up which cloud AI services apps connect to.");
var aiCmd = new Command("ai", "List AI apps, agents and model servers running now, with CPU, memory and GPU/NPU use.") { aiSeconds, noCloud, json };
aiCmd.SetHandler(async ctx =>
{
    if (!RequireAdmin(ctx)) return;
    var secs = Math.Clamp(ctx.ParseResult.GetValueForOption(aiSeconds), 2, 600);
    var asJson = ctx.ParseResult.GetValueForOption(json);
    (asJson ? Console.Error : Console.Out).WriteLine($"Measuring AI workloads for {secs} s...");
    var snap = await new WindowsAiCollector(Path.Combine(contentDir, "ai-catalog.yaml"), !ctx.ParseResult.GetValueForOption(noCloud))
        .CollectAsync(TimeSpan.FromSeconds(secs), ctx.GetCancellationToken());
    if (asJson) { Console.Out.WriteLine(JsonSerializer.Serialize(snap, TracewrightJson.Options)); }
    else
    {
        if (snap.Unavailable is { } why) Console.WriteLine($"! not measured: {why}");
        Console.WriteLine($"{snap.Workloads.Count} AI workload(s) | CPU {snap.TotalCpuPercent:0.#}% of machine | RAM {snap.TotalMemoryUsedBytes / 1073741824.0:0.0} GB");
        foreach (var w in snap.Workloads)
        {
            Console.WriteLine($"  {w.App,-28} {Tracewright.Core.Ai.AiKinds.Label(w.Kind),-26} CPU {w.CpuPercent,5:0.#}%  RAM {w.MemoryBytes / 1048576.0,7:0} MB  GPU/NPU {w.AcceleratorPercent,5:0.#}%" +
                (w.GpuMemoryBytes > 0 ? $"  VRAM {w.GpuMemoryBytes / 1048576.0:0} MB" : "") + (w.CloudServices.Count > 0 ? $"  -> {string.Join(", ", w.CloudServices)}" : ""));
            foreach (var ev in w.Evidence) Console.WriteLine($"      - {ev}");
        }
    }
    ctx.ExitCode = snap.Unavailable is null ? ExitCodes.Healthy : ExitCodes.CaptureFailed;
});

// tw playbooks list
var playbooksList = new Command("list", "List symptom playbooks.");
playbooksList.SetHandler(() =>
{
    foreach (var p in PlaybookLoader.LoadAll(Path.Combine(contentDir, "playbooks")))
        Console.WriteLine($"{p.Id,-20} {p.Title}  (depths: {string.Join(", ", p.Durations.Keys)})");
});
var playbooks = new Command("playbooks", "Symptom playbooks.") { playbooksList };

// tw fix list|apply|revert, tw verify
var runOpt = new Option<string>("--run", "Run id (r-yyyyMMdd-HHmmss) or run folder.") { IsRequired = true };
var fixIdArg = new Argument<string>("fix-id", "A fix id from 'tw fix list'.");
var yesOpt = new Option<bool>("--yes", "Confirm: apply the change. Without it nothing is changed.");
string RunDirOf(System.CommandLine.Invocation.InvocationContext ctx)
{
    var r = ctx.ParseResult.GetValueForOption(runOpt)!;
    return Directory.Exists(r) ? Path.GetFullPath(r) : Path.Combine(RunStore.DefaultRoot, r);
}
var fixList = new Command("list", "Fixes proposed for a run's findings, and what was applied.") { runOpt, json };
fixList.SetHandler(ctx =>
{
    var rf = RunFixes.Load(RunDirOf(ctx));
    if (ctx.ParseResult.GetValueForOption(json))
        Console.Out.WriteLine(JsonSerializer.Serialize(new { rf.RunId, proposals = rf.Proposals, journal = rf.Journal }, TracewrightJson.Options));
    else
    {
        if (rf.Proposals.Count == 0) Console.WriteLine($"No fixes proposed for {rf.RunId} (no findings that Tracewright or you can act on).");
        foreach (var p in rf.Proposals)
        {
            var state = rf.Journal.LastOrDefault(j => j.FixId == p.FixId)?.Status.ToString().ToLowerInvariant();
            Console.WriteLine($"{(p.ProposeOnly ? "recommendation" : "fix"),-15} {p.FixId}{(state is null ? "" : $"  [{state}]")}");
            Console.WriteLine($"   {p.Title} ({p.RuleId}, risk {p.Risk.ToString().ToLowerInvariant()}{(p.ResetsNetwork ? ", network drops for a few seconds" : "")})");
            Console.WriteLine($"   {p.Why}");
        }
    }
    ctx.ExitCode = ExitCodes.Healthy;
});
var fixApply = new Command("apply", "Apply one proposed fix (reversible). Requires --yes.") { fixIdArg, runOpt, yesOpt, json };
fixApply.SetHandler(async ctx =>
{
    if (!RequireAdmin(ctx)) return;
    try
    {
        var rf = RunFixes.Load(RunDirOf(ctx));
        var p = rf.Find(ctx.ParseResult.GetValueForArgument(fixIdArg));
        if (!ctx.ParseResult.GetValueForOption(yesOpt))
        {
            Console.WriteLine($"Would apply: {p.Title}\n  {p.Why}\nRe-run with --yes to apply. Undo any time with: tw fix revert {p.FixId} --run {rf.RunId}");
            ctx.ExitCode = ExitCodes.Healthy; return;
        }
        var e = await new FixEngine(WindowsFixActions.All).ApplyAsync(rf.RunDir, p, true, () => DateTimeOffset.Now, ctx.GetCancellationToken());
        if (ctx.ParseResult.GetValueForOption(json)) Console.Out.WriteLine(JsonSerializer.Serialize(e, TracewrightJson.Options));
        else if (e.Status == FixStatus.Applied)
            Console.WriteLine($"Applied: {p.Title}\nVerify in 15 minutes with: tw verify --run {rf.RunId}\nUndo with: tw fix revert {p.FixId} --run {rf.RunId}");
        else Console.WriteLine($"Not applied: {e.Error}");
        ctx.ExitCode = e.Status == FixStatus.Applied ? ExitCodes.Healthy : ExitCodes.Error;
    }
    catch (Exception ex) when (ex is FixException or IOException or InvalidDataException)
    { Console.Error.WriteLine(ex.Message); ctx.ExitCode = ExitCodes.Error; }
});
var fixRevert = new Command("revert", "Undo a fix applied in a run (restores the recorded original setting).") { fixIdArg, runOpt, json };
fixRevert.SetHandler(async ctx =>
{
    if (!RequireAdmin(ctx)) return;
    try
    {
        var dir = RunDirOf(ctx);
        var e = await new FixEngine(WindowsFixActions.All).RevertAsync(dir, ctx.ParseResult.GetValueForArgument(fixIdArg), () => DateTimeOffset.Now, ctx.GetCancellationToken());
        if (ctx.ParseResult.GetValueForOption(json)) Console.Out.WriteLine(JsonSerializer.Serialize(e, TracewrightJson.Options));
        else Console.WriteLine(e.Status == FixStatus.Reverted ? $"Reverted {e.FixId}: the original setting is back." : $"Revert failed: {e.Error}");
        ctx.ExitCode = e.Status == FixStatus.Reverted ? ExitCodes.Healthy : ExitCodes.Error;
    }
    catch (Exception ex) when (ex is FixException or IOException or InvalidDataException)
    { Console.Error.WriteLine(ex.Message); ctx.ExitCode = ExitCodes.Error; }
});
var fixCmd = new Command("fix", "List, apply or revert fixes for a run's findings.") { fixList, fixApply, fixRevert };

var verify = new Command("verify", "Re-measure after a fix (waits for the 15-minute gate) and compare before/after.") { runOpt, json };
verify.SetHandler(async ctx =>
{
    if (!RequireAdmin(ctx)) return;
    try
    {
        var rf = RunFixes.Load(RunDirOf(ctx));
        var applied = rf.LastAppliedAt ?? throw new FixException($"No fix is applied in {rf.RunId}; nothing to verify.");
        var gateMinutes = RuleThresholds.Load(Path.Combine(contentDir, "rules.yaml")).Gate.Minutes;
        if (Verifier.GateBlock(new WindowsUptimeProvider().Uptime, applied, DateTimeOffset.Now, gateMinutes) is { } wait)
        {
            Console.WriteLine(wait);
            ctx.ExitCode = ExitCodes.GateNotMet; return;
        }
        var orchestrator = new DiagnoseOrchestrator(new WindowsInventoryCollector(), new PdhCounterSampler(),
            new WindowsUptimeProvider(), RuleCatalog.CreateEngine(), new RunStore(RunStore.DefaultRoot, SecureDirectory.Ensure), contentDir,
            new WindowsAiCollector(Path.Combine(contentDir, "ai-catalog.yaml")), new WindowsTraceCollector(contentDir),
            processes: new WindowsProcessCpuCollector(), remote: new WindowsRemoteDisplayCollector());
        Console.WriteLine($"Re-measuring {rf.Symptom} at {rf.Depth} depth...");
        var progress = new SyncProgress<RunEvent>(e => { if (TextRenderer.RenderEvent(e, false) is { } l && e.Kind != RunEventKind.StepStart) Console.WriteLine(l); });
        var after = await orchestrator.RunAsync(new DiagnoseRequest(rf.Symptom, rf.Depth, false), progress, ctx.GetCancellationToken());
        var result = Verifier.Compare(rf.Findings, after.Findings);
        var doc = new { run = rf.RunId, afterRun = after.RunId, verdict = result.Verdict.ToString(), result.Summary, result.Changes };
        File.WriteAllText(Path.Combine(rf.RunDir, "verify.json"), JsonSerializer.Serialize(doc, TracewrightJson.Options));
        if (ctx.ParseResult.GetValueForOption(json)) Console.Out.WriteLine(JsonSerializer.Serialize(doc, TracewrightJson.Options));
        else
        {
            Console.WriteLine();
            Console.WriteLine(result.Summary);
            foreach (var c in result.Changes)
                Console.WriteLine($"  {c.RuleId}  {c.Metric}: {c.Before:0.##} -> {(c.After is { } a ? a.ToString("0.##") : "no longer flagged")} (threshold {c.Threshold:0.##})");
            if (result.Verdict == VerifyVerdict.Worse)
                foreach (var j in rf.Journal.Where(j => j.Status == FixStatus.Applied))
                    Console.WriteLine($"  Revert: tw fix revert {j.FixId} --run {rf.RunId}");
        }
        ctx.ExitCode = result.Verdict == VerifyVerdict.Fixed ? ExitCodes.Healthy : ExitCodes.Finding;
    }
    catch (Exception ex) when (ex is FixException or IOException or InvalidDataException)
    { Console.Error.WriteLine(ex.Message); ctx.ExitCode = ExitCodes.Error; }
});

// tw model list|pull|use
Func<ReportDocument, CancellationToken, Task<NarrationResult>>? Narration()
{
    try
    {
        var local = new LocalNarration(ModelCatalog.Load(Path.Combine(contentDir, "models.yaml")), new ModelStore(ModelStore.DefaultRoot),
            Path.Combine(contentDir, "prompts", "narrate-v5.md"));
        return local.NarrateAsync;
    }
    catch { return null; } // no catalog: run without an explanation step
}
var modelIdArg = new Argument<string>("model-id", "A model id from 'tw model list', or 'none'.");
var modelList = new Command("list", "Local models for the plain-language explanation, and which is selected.") { json };
modelList.SetHandler(ctx =>
{
    var cat = ModelCatalog.Load(Path.Combine(contentDir, "models.yaml"));
    var store = new ModelStore(ModelStore.DefaultRoot);
    if (ctx.ParseResult.GetValueForOption(json))
        Console.Out.WriteLine(JsonSerializer.Serialize(new { selected = store.Selected, recommended = cat.Default,
            models = cat.Models.Select(m => new { m.Id, m.Title, m.License, m.SizeBytes, installed = store.Installed(m) }) }, TracewrightJson.Options));
    else
    {
        Console.WriteLine($"Selected: {store.Selected ?? "none (explanations come from templates)"}   Recommended: {cat.Default}");
        foreach (var m in cat.Models)
            Console.WriteLine($"  {(store.Selected == m.Id ? "*" : " ")} {m.Id,-16} {(store.Installed(m) ? "installed" : "-"),-10} {m.SizeBytes / 1e9,4:0.0} GB  {m.Title}  [{m.License}]");
    }
    ctx.ExitCode = ExitCodes.Healthy;
});
var modelPull = new Command("pull", "Download and verify a model (and the llama.cpp runtime) from models.yaml.") { modelIdArg };
modelPull.SetHandler(async ctx =>
{
    if (!RequireAdmin(ctx)) return;
    try
    {
        var cat = ModelCatalog.Load(Path.Combine(contentDir, "models.yaml"));
        var store = new ModelStore(ModelStore.DefaultRoot);
        Directory.CreateDirectory(store.Root);
        SecureDirectory.Ensure(store.Root);
        await LocalNarration.PullAsync(cat, store, cat.Get(ctx.ParseResult.GetValueForArgument(modelIdArg)),
            new SyncProgress<string>(Console.WriteLine), ctx.GetCancellationToken());
        ctx.ExitCode = ExitCodes.Healthy;
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidDataException or HttpRequestException or IOException)
    { Console.Error.WriteLine(ex.Message); ctx.ExitCode = ExitCodes.Error; }
});
var modelUse = new Command("use", "Select the model for explanations ('none' = templates only).") { modelIdArg };
modelUse.SetHandler(ctx =>
{
    if (!RequireAdmin(ctx)) return;
    var cat = ModelCatalog.Load(Path.Combine(contentDir, "models.yaml"));
    var store = new ModelStore(ModelStore.DefaultRoot);
    var id = ctx.ParseResult.GetValueForArgument(modelIdArg);
    if (id.Equals("none", StringComparison.OrdinalIgnoreCase)) { store.Select(null); Console.WriteLine("Explanations will come from templates."); ctx.ExitCode = 0; return; }
    try
    {
        var m = cat.Get(id);
        if (!store.Installed(m)) { Console.Error.WriteLine($"{m.Id} is not installed. Run: tw model pull {m.Id}"); ctx.ExitCode = ExitCodes.Error; return; }
        store.Select(m.Id);
        Console.WriteLine($"Explanations will be written by {m.Title}.");
        ctx.ExitCode = ExitCodes.Healthy;
    }
    catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); ctx.ExitCode = ExitCodes.Error; }
});
// tw export --run <id>
var outOpt = new Option<string?>("--out", "Zip path (default: <run id>-redacted.zip in the current folder).");
var noRedactOpt = new Option<bool>("--no-redact", "Keep IP and MAC addresses (only for sharing privately).");
var export = new Command("export", "Zip a run's report and evidence for sharing; IP and MAC addresses are redacted.") { runOpt, outOpt, noRedactOpt };
export.SetHandler(ctx =>
{
    if (!RequireAdmin(ctx)) return;
    var dir = RunDirOf(ctx);
    if (!Directory.Exists(dir)) { Console.Error.WriteLine($"Run not found: {dir}"); ctx.ExitCode = ExitCodes.Error; return; }
    var redact = !ctx.ParseResult.GetValueForOption(noRedactOpt);
    var zip = Path.GetFullPath(ctx.ParseResult.GetValueForOption(outOpt) ?? $"{Path.GetFileName(dir)}{(redact ? "-redacted" : "")}.zip");
    try
    {
        var r = RunExport.Create(dir, zip, redact);
        Console.WriteLine(redact
            ? $"Wrote {r.ZipPath}\n  {string.Join(", ", r.Files)}; {r.AddressesRedacted} IP and {r.MacsRedacted} MAC addresses replaced. Traces are not included."
            : $"Wrote {r.ZipPath}\n  NOT redacted: it contains IP and MAC addresses from your network.");
        ctx.ExitCode = ExitCodes.Healthy;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
    { Console.Error.WriteLine(ex.Message); ctx.ExitCode = ExitCodes.Error; }
});

var modelCmd = new Command("model", "Optional local model that writes the plain-language explanation.") { modelList, modelPull, modelUse };

var root = new RootCommand("Tracewright: symptom-to-root-cause troubleshooting for Windows.") { inventory, diagnose, analyze, aiCmd, playbooks, fixCmd, verify, modelCmd, export };
try { return await root.InvokeAsync(args); }
finally { if (ansi) Console.OutputEncoding = previousEncoding; }

static bool RequireAdmin(System.CommandLine.Invocation.InvocationContext ctx)
{
    using var id = WindowsIdentity.GetCurrent();
    if (new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator)) return true;
    Console.Error.WriteLine("Tracewright needs an elevated (Administrator) prompt.");
    ctx.ExitCode = ExitCodes.NeedsAdmin;
    return false;
}

static void PrintInventory(InventorySnapshot s, IReadOnlyList<DriverInfo> drivers, string? layer)
{
    if (layer is null or "adapters")
    {
        Console.WriteLine("ADAPTERS");
        foreach (var a in s.Adapters) Console.WriteLine($"  {a.Name,-28} {(a.Up ? "up" : "down"),-5} {(a.Physical ? "physical" : "virtual"),-9} " +
            $"{(a.RssEnabled is null ? "" : a.RssEnabled.Value ? "RSS on" : "RSS OFF"),-8} {a.DriverFile ?? "",-18} {a.Description}");
    }
    if (layer is null or "ndis")
    {
        Console.WriteLine("NDIS FILTERS (LWF)");
        foreach (var b in s.Lwfs) Console.WriteLine($"  {b.Adapter,-28} {(b.Enabled ? "enabled" : "disabled"),-9} {b.ComponentId,-24} {b.DisplayName}");
    }
    if (layer is null or "ndis" or "wfp")
    {
        Console.WriteLine("NETWORK ADD-ONS (WFP callout drivers)");
        foreach (var n in (s.Network ?? []).Where(n => n.Role == NetRole.WfpCallout))
            Console.WriteLine($"  {(n.ThirdParty ? "3P" : "  ")} {n.DriverFile,-24} {n.Name}");
    }
    if (layer is null or "minifilter")
    {
        Console.WriteLine("FS MINIFILTERS");
        foreach (var f in s.MiniFilters.OrderByDescending(f => double.TryParse(f.Altitude, System.Globalization.CultureInfo.InvariantCulture, out var a) ? a : 0))
            Console.WriteLine($"  {f.Name,-28} altitude {f.Altitude,-10} instances {f.Instances}");
    }
    if (layer is null or "drivers")
    {
        Console.WriteLine($"KERNEL DRIVERS ({drivers.Count} running, {drivers.Count(d => d.ThirdParty)} third-party)");
        foreach (var d in drivers.OrderByDescending(d => d.ThirdParty).ThenBy(d => d.Name))
            Console.WriteLine($"  {(d.ThirdParty ? "3P" : "  ")} {d.Name,-24} {d.Version ?? "",-22} {d.Signer ?? ""}");
    }
    foreach (var (k, v) in s.Unavailable) Console.WriteLine($"! {k} unavailable: {v}");
}

static class ConsoleMode
{
    private const int STD_OUTPUT_HANDLE = -11;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int n);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr h, out uint mode);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr h, uint mode);

    /// <summary>conhost on Windows 10 / Server 2019 prints raw escape codes unless VT processing is switched on.</summary>
    public static bool TryEnableVt()
    {
        var h = GetStdHandle(STD_OUTPUT_HANDLE);
        if (!GetConsoleMode(h, out var mode)) return false;
        return (mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING) != 0 || SetConsoleMode(h, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
    }
}

/// <summary>Progress&lt;T&gt; posts to the thread pool, which reorders console lines; this one invokes inline.</summary>
sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    private readonly object gate = new();
    public void Report(T value) { lock (gate) handler(value); }
}
