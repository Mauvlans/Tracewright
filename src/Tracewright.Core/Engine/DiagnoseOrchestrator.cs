using System.Diagnostics;
using Tracewright.Core.Collectors;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Report;
using Tracewright.Core.Rules;
using Tracewright.Core.Store;

namespace Tracewright.Core.Engine;

public record DiagnoseResult(string RunId, Evidence Evidence, IReadOnlyList<Finding> Findings, int ExitCode, string RunDir,
    ReportDocument Report);

public sealed class DiagnoseOrchestrator(IInventoryCollector inv, ICounterSampler sampler, IUptimeProvider uptime,
    RuleEngine rules, RunStore store, string contentDir, Tracewright.Core.Ai.IAiCollector? ai = null,
    Tracewright.Core.Trace.ITraceCollector? trace = null,
    Func<ReportDocument, CancellationToken, Task<Tracewright.Core.Reasoning.NarrationResult>>? narrate = null,
    IProcessCpuCollector? processes = null, Tracewright.Core.Remote.IRemoteDisplayCollector? remote = null)
{
    public static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(1);

    public async Task<DiagnoseResult> RunAsync(DiagnoseRequest r, IProgress<RunEvent> progress, CancellationToken ct)
    {
        // Validate everything that can fail cheaply before touching disk.
        var playbooks = PlaybookLoader.LoadAll(Path.Combine(contentDir, "playbooks"));
        var playbook = playbooks.FirstOrDefault(p => p.Id.Equals(r.Symptom, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown symptom '{r.Symptom}'. Valid: {string.Join(", ", playbooks.Select(p => p.Id))}.");
        if (!playbook.Durations.TryGetValue(r.Depth, out var duration))
            throw new ArgumentException($"Depth '{r.Depth}' is not defined for '{playbook.Id}'. Valid: {string.Join(", ", playbook.Durations.Keys)}.");
        var thresholds = RuleThresholds.Load(Path.Combine(contentDir, "rules.yaml"));

        var runDir = store.Create(DateTimeOffset.Now);
        var runId = Path.GetFileName(runDir);
        try
        {
            var inventory = await Step(progress, "Inventory", () => inv.CollectAsync(ct),
                s => $"{s.Drivers.Count(d => d.ThirdParty)} third-party drivers · {s.MiniFilters.Count} minifilters · {s.Lwfs.Count} NDIS filters" +
                     (s.Unavailable.Count > 0 ? $" · unavailable: {string.Join(", ", s.Unavailable.Keys)}" : ""),
                s => s.Unavailable.Count > 0);

            var up = uptime.Uptime;
            var gate = TimeSpan.FromMinutes(thresholds.Gate.Minutes);
            var preGate = up < gate;
            progress.Report(new RunEvent(RunEventKind.StepEnd, $"Uptime gate: {up.TotalMinutes:0} min {(preGate ? "<" : "≥")} {gate.TotalMinutes:0} min",
                new { uptimeMinutes = up.TotalMinutes, preGate }, TimeSpan.Zero, preGate));

            var ticks = new Progress<SampleTick>(t => progress.Report(new RunEvent(RunEventKind.Tick, t.Name, t)));
            // AI workloads are measured over the same window as the baseline, in parallel.
            var aiTask = ai?.CollectAsync(duration, ct);
            // Per-process CPU time over the same window (who is busy, and whether someone used the keyboard/mouse).
            var procTask = processes?.CollectAsync(duration, ct);
            // Remote-session counters only for playbooks that judge them (screen-slow).
            var remoteTask = playbook.Rules.Any(x => x.StartsWith("RDP-", StringComparison.Ordinal)) ? remote?.CollectAsync(duration, ct) : null;
            // Standard/deep add a kernel + packet trace over the same window (quick stays counters-only).
            var traceTask = trace is not null && !r.Depth.Equals("quick", StringComparison.OrdinalIgnoreCase)
                ? trace.CaptureAsync(duration, r.KeepTrace ? runDir : null, ct, playbook.Packets) : null;
            var counters = await Step(progress, $"PerfMon baseline · {duration.TotalSeconds:0}s",
                () => sampler.SampleAsync(playbook.Counters, duration, SampleInterval, ticks, ct),
                c => $"{c.Count} series", _ => false);
            Tracewright.Core.Ai.AiSnapshot? aiSnap = null;
            if (aiTask is not null)
            {
                aiSnap = await aiTask;
                progress.Report(new RunEvent(RunEventKind.StepEnd, aiSnap.Unavailable is { } why
                    ? $"AI workloads: not measured ({why})"
                    : $"AI workloads: {aiSnap.Workloads.Count} found · CPU {aiSnap.TotalCpuPercent:0.#}% · RAM {aiSnap.TotalMemoryUsedBytes / (1024.0 * 1024 * 1024):0.0} GB",
                    aiSnap, TimeSpan.Zero, aiSnap.Unavailable is not null));
            }

            ProcessCpuSnapshot? procSnap = null;
            if (procTask is not null)
            {
                procSnap = IdleCatalog.Load(Path.Combine(contentDir, "idle-catalog.yaml")).Annotate(await procTask);
                var busiest = procSnap.Top.FirstOrDefault();
                progress.Report(new RunEvent(RunEventKind.StepEnd, procSnap.Unavailable is { } why
                    ? $"Processes: not measured ({why})"
                    : $"Processes: CPU {procSnap.TotalCpuPercent:0.#}% of the PC" +
                      (busiest is null ? "" : $" · busiest {busiest.Name} {busiest.Cores:0.##} cores") +
                      (procSnap.UserActiveSeconds is > 0 and var u ? $" · PC in use {u} s" : ""),
                    procSnap, TimeSpan.Zero, procSnap.Unavailable is not null));
            }

            Tracewright.Core.Remote.RemoteDisplaySnapshot? remoteSnap = null;
            if (remoteTask is not null)
            {
                remoteSnap = await remoteTask;
                var s0 = remoteSnap.Primary;
                progress.Report(new RunEvent(RunEventKind.StepEnd, remoteSnap.Unavailable is { } why
                    ? $"Remote session: not measured ({why})"
                    : s0 is null ? "Remote session: none on this PC" + (remoteSnap.InRemoteSession ? " (Tracewright is in one, but Windows reported no counters for it)" : "")
                    : $"Remote session {s0.Instance}: picture quality {s0.FrameQuality:0}% · {s0.OutputFps:0.#}/{s0.InputFps:0.#} frames/s sent · " +
                      $"{(s0.Udp ? "UDP" : "TCP only")}, {s0.RttMs:0} ms · {s0.ActiveSeconds} s with screen changes",
                    remoteSnap, TimeSpan.Zero, remoteSnap.Unavailable is not null));
            }

            Tracewright.Core.Trace.TraceDigest? traceDigest = null;
            if (traceTask is not null)
            {
                traceDigest = await traceTask;
                var d = traceDigest;
                var msg = d.DpcIsr is null && d.Packets is null
                    ? $"Kernel trace: not captured ({string.Join("; ", d.Notes)})"
                    : "Kernel trace: " + string.Join(" · ", new string?[]
                    {
                        d.DpcStacks?.Modules.FirstOrDefault(m => !Rules.Cpu001DpcHog.Dispatchers.Contains(m.Module)) is { } sm
                            ? $"top driver in DPC/ISR {sm.Module} {sm.WorstCpuPercent:0.##}% of CPU {sm.WorstCpu}"
                            : d.DpcIsr is { } k ? (k.Drivers.FirstOrDefault() is { } top ? $"top DPC/ISR {top.Module} {top.WorstCpuPercent:0.#}% of CPU {top.WorstCpu}" : "no DPC/ISR activity") : "DPC/ISR: not captured",
                        !playbook.Packets ? null
                            : d.Packets is { } pk ? (pk.Sources.FirstOrDefault() is { } src ? $"top non-unicast {src.Source} ({src.Protocol}) {src.SharePercent:0}%" : $"{pk.NonUnicastPps:0} non-unicast pkt/s") : "packets: not captured (" + string.Join("; ", d.Notes) + ")",
                        d.SystemThreads is { DpcIsrSamples: > 0 } stt && !playbook.Packets
                            ? $"Windows kernel threads {stt.DpcIsrSamples / 1000.0 / Math.Max(1, d.WindowSeconds):0.##} cores" : null, // 1 ms samples
                    }.OfType<string>());
                // Packets missing only matters when the playbook asked for them (cpu-idle does not).
                progress.Report(new RunEvent(RunEventKind.StepEnd, msg, d, TimeSpan.Zero, d.DpcIsr is null || (playbook.Packets && d.Packets is null)));
            }

            // The trace only adds names (who sent, which driver); every rule still judges from PerfMon. A missing trace is
            // reported in trace.notes and shown to the user, but it never turns a healthy verdict into "inconclusive"
            // (Adam's healthy PC showed Inconclusive only because another tool held pktmon).
            var gaps = EvidenceGaps.Find(playbook, counters, inventory).ToList();
            if (playbook.Rules.Contains("IDLE-001") && procSnap is not { Unavailable: null })
                gaps.Add("per-process CPU not measured" + (procSnap?.Unavailable is { } pw ? $": {pw}" : ""));
            // An idle check on a PC that was in use can't say "healthy" (maintainer's desktop: 45 of 120 s with input, so
            // 8% CPU was partly his own work). The gap makes a quiet result inconclusive; findings are already contributing.
            if (playbook.Rules.Contains("IDLE-001") && procSnap is { UserActiveSeconds: { } act } &&
                act > thresholds.Idle001.UserActivePercent / 100 * procSnap.WindowSeconds)
                gaps.Add($"the PC was in use for {act} of {procSnap.WindowSeconds:0} seconds (keyboard/mouse); run the check again and leave the PC alone until it finishes");
            // screen-slow judges the remote session from seconds when its screen changed. No session, or a session that
            // barely drew anything, can't be called healthy (the local-screen checks come later).
            if (playbook.Rules.Any(x => x.StartsWith("RDP-", StringComparison.Ordinal)))
            {
                if (remoteSnap is null || remoteSnap.Unavailable is not null)
                    gaps.Add("remote session counters not measured" + (remoteSnap?.Unavailable is { } rw ? $": {rw}" : ""));
                else if (remoteSnap.Primary is not { } rs)
                    gaps.Add("no remote session (Windows 365, Azure Virtual Desktop or Remote Desktop) was found on this PC; run Tracewright inside the remote session. Checks for this PC's own screen are not built yet");
                else if (rs.ActiveSeconds < thresholds.Rdp.MinActiveSeconds)
                    gaps.Add($"the remote screen changed in only {rs.ActiveSeconds} of {remoteSnap.WindowSeconds:0} seconds; keep using the session (scroll, switch windows) while the check runs");
            }
            var evidence = new Evidence(traceDigest is null ? "1" : "2", DateTimeOffset.Now, up, preGate, counters, inventory, gaps, aiSnap, traceDigest, procSnap, remoteSnap);
            var findings = rules.Run(evidence, playbook, thresholds);
            progress.Report(new RunEvent(RunEventKind.StepEnd, $"Rules: {playbook.Rules.Count} evaluated · {findings.Count} fired",
                null, TimeSpan.Zero, findings.Count > 0));
            foreach (var f in findings) progress.Report(new RunEvent(RunEventKind.Finding, f.Title, f));

            var exit = ExitCodes.From(findings, preGate, gaps.Count > 0);
            var report = ReportDocument.Create(runId, r, playbook, evidence, findings, exit, thresholds.Gate.Minutes);
            if (narrate is not null)
            {
                // The explanation never changes the verdict: it is written from the decided report, checked, and falls
                // back to a template. It is its own step so a slow model is visible, not a hang.
                var n = await Step(progress, "Explanation", () => narrate(report, ct),
                    x => x.Source == Tracewright.Core.Reasoning.NarrationSource.Template
                        ? (x.ModelId is null ? "template" : $"template ({x.ModelId}'s text was rejected or it could not run)")
                        : $"written by {x.ModelId}{(x.Source == Tracewright.Core.Reasoning.NarrationSource.ModelAfterRetry ? " (second try)" : "")}",
                    x => x.ModelId is not null && x.Source == Tracewright.Core.Reasoning.NarrationSource.Template);
                report = report with { Narration = n };
            }
            store.Write(runDir, "inventory.json", inventory);
            store.Write(runDir, "evidence.json", evidence);
            store.Write(runDir, "findings.json", findings);
            store.Write(runDir, "report.json", report);
            return new DiagnoseResult(runId, evidence, findings, exit, runDir, report);
        }
        catch
        {
            store.Delete(runDir); // no half-written runs on cancel or failure
            throw;
        }
    }

    private static async Task<T> Step<T>(IProgress<RunEvent> progress, string name, Func<Task<T>> work,
        Func<T, string> summary, Func<T, bool> warn)
    {
        progress.Report(new RunEvent(RunEventKind.StepStart, name));
        var sw = Stopwatch.StartNew();
        var result = await work();
        // Data carries the step result (e.g. the inventory snapshot) so live UIs can use it before the run finishes.
        progress.Report(new RunEvent(RunEventKind.StepEnd, $"{name}: {summary(result)}", result, sw.Elapsed, warn(result)));
        return result;
    }
}
