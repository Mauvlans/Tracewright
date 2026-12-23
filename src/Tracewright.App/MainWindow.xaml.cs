using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Tracewright.Core;
using Tracewright.Core.Ai;
using Tracewright.Core.Collectors;
using Tracewright.Core.Engine;
using Tracewright.Core.Fixes;
using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Presentation;
using Tracewright.Core.Reasoning;
using Tracewright.Core.Report;
using Tracewright.Core.Rules;
using Tracewright.Core.Store;
using Tracewright.Windows;

namespace Tracewright.App;

public partial class MainWindow : Window
{
    private readonly string contentDir = Path.Combine(AppContext.BaseDirectory, "content");
    private readonly ObservableCollection<StepVm> steps = [];
    private IReadOnlyList<Playbook> playbooks = [];
    private CancellationTokenSource? cts;
    private LiveMetrics? live;
    private bool idleRun;
    private (ReportDocument Report, string RunDir)? shown;
    private ListCollectionView? inventoryView;
    private readonly DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer gateTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private RunFixes? fixes;
    private (StepVm Step, DateTime Started, TimeSpan Duration)? timedStep;

    public MainWindow()
    {
        InitializeComponent();
        // Fit the work area (taskbar excluded) so the title bar and footer are never off-screen on small displays.
        var wa = SystemParameters.WorkArea;
        Width = Math.Min(1200, wa.Width * 0.95);
        Height = Math.Min(820, wa.Height * 0.95);
        VersionText.Text = $"v{typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} · MIT · local only";
        Steps.ItemsSource = steps;
        progressTimer.Tick += (_, _) =>
        {
            if (timedStep is not { } t) return;
            t.Step.Progress = Math.Min(100, (DateTime.Now - t.Started).TotalMilliseconds / t.Duration.TotalMilliseconds * 100);
        };
        InventoryLayer.ItemsSource = new[] { "All layers" }.Concat(InventoryRows.Layers).ToArray();
        InventoryLayer.SelectedIndex = 0;
        gateTimer.Tick += (_, _) => RenderVerify();
        Loaded += (_, _) => Init();
    }

    private void Init()
    {
        try
        {
            playbooks = PlaybookLoader.LoadAll(Path.Combine(contentDir, "playbooks"));
            Symptoms.ItemsSource = playbooks;
            Symptoms.SelectedIndex = 0;
        }
        catch (Exception ex) { ShowError(ex); }
        RefreshUptime();
        RefreshModels();
        Navigate("Diagnose");
        HandleArgs(Environment.GetCommandLineArgs().Skip(1).ToArray());
    }

    /// <summary>Optional: <c>Tracewright.exe [--run r-id] --page inventory|history|findings|ai|fix</c> or <c>--start network-slow [quick|standard]</c>
    /// (desktop shortcuts, and scripted UI verification).</summary>
    private async void HandleArgs(string[] args)
    {
        var r = Array.FindIndex(args, a => a.Equals("--run", StringComparison.OrdinalIgnoreCase));
        if (r >= 0 && r + 1 < args.Length && RunHistory.Load(RunStore.DefaultRoot).FirstOrDefault(x => x.Report.RunId == args[r + 1]) is { } past)
            ShowReport(past.Report, past.RunDir);
        var i = Array.FindIndex(args, a => a.Equals("--page", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < args.Length)
        {
            var page = args[i + 1].ToLowerInvariant() switch { "inventory" => "Inventory", "history" => "History", "findings" => "Findings", "ai" => "Ai", "fix" => "Fix", _ => "Diagnose" };
            Navigate(page);
        }
        i = Array.FindIndex(args, a => a.Equals("--start", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < args.Length && playbooks.FirstOrDefault(p => p.Id.Equals(args[i + 1], StringComparison.OrdinalIgnoreCase)) is { } pb)
        {
            var depth = i + 2 < args.Length && pb.Durations.ContainsKey(args[i + 2]) ? args[i + 2] : pb.Durations.Keys.First();
            await RunAsync(pb, depth);
        }
    }

    // ---------- navigation ----------
    private void Navigate(string page)
    {
        foreach (ListBoxItem item in Nav.Items)
            if ((string)item.Tag == page && !item.IsSelected) { item.IsSelected = true; return; }
        DiagnosePage.Visibility = page == "Diagnose" ? Visibility.Visible : Visibility.Collapsed;
        RunPage.Visibility = page == "Run" ? Visibility.Visible : Visibility.Collapsed;
        FindingsPage.Visibility = page == "Findings" ? Visibility.Visible : Visibility.Collapsed;
        FixPage.Visibility = page == "Fix" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "Fix") { RenderFixes(); gateTimer.Start(); } else gateTimer.Stop();
        InventoryPage.Visibility = page == "Inventory" ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = page == "History" ? Visibility.Visible : Visibility.Collapsed;
        AiPage.Visibility = page == "Ai" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "Ai" && !aiLoaded) { aiLoaded = true; _ = LoadAiAsync(); }
        if (page == "Inventory" && inventoryView is null) _ = LoadInventoryAsync();
        if (page == "History") LoadHistory();
        if (page == "Diagnose") RefreshUptime();
    }

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is ListBoxItem item) Navigate((string)item.Tag);
    }

    // ---------- diagnose ----------
    private void Symptoms_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Symptoms.SelectedItem is not Playbook p) return;
        Depth.ItemsSource = p.Durations.Select(d => new DepthOption(d.Key, d.Value)).ToArray();
        Depth.SelectedIndex = 0;
    }

    private void RefreshUptime()
    {
        double gate = 15;
        try { gate = RuleThresholds.Load(Path.Combine(contentDir, "rules.yaml")).Gate.Minutes; } catch { }
        var up = new WindowsUptimeProvider().Uptime;
        if (up.TotalMinutes < gate)
        {
            UptimeIcon.Text = "\uE7BA";
            UptimeIcon.Foreground = (Brush)FindResource("WarnBrush");
            UptimeTitle.Text = $"This PC started or woke up {Minutes(up)} ago";
            UptimeText.Text = $"Many network problems hide for a while after a restart. You can run now, but results are more reliable after {gate:0} minutes. Tracewright runs locally and changes nothing.";
        }
        else
        {
            UptimeIcon.Text = "\uEA18";
            UptimeIcon.Foreground = (Brush)FindResource("AccentBrush");
            UptimeTitle.Text = "Runs locally";
            UptimeText.Text = $"Evidence stays on this PC and nothing is changed. Up for {FormatSpan(up)}, so results are reliable.";
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (Symptoms.SelectedItem is not Playbook p || Depth.SelectedItem is not DepthOption d) return;
        await RunAsync(p, d.Key);
    }

    private async void RunAgain_Click(object sender, RoutedEventArgs e)
    {
        var p = playbooks.FirstOrDefault(x => x.Id == shown?.Report.Symptom) ?? playbooks.FirstOrDefault();
        if (p is null) return;
        await RunAsync(p, shown?.Report.Depth is { } depth && p.Durations.ContainsKey(depth) ? depth : p.Durations.Keys.First());
    }

    private async Task<DiagnoseResult?> RunAsync(Playbook p, string depth, bool showFindings = true)
    {
        if (cts is not null) { Navigate("Run"); return null; }
        cts = new CancellationTokenSource();
        steps.Clear();
        live = null;
        TileNonUnicast.Text = TileCpu.Text = TileRetrans.Text = "–";
        Spark.Points = new PointCollection();
        // Tiles follow the symptom: network counters for network-slow, whole-PC CPU for cpu-idle.
        // screen-slow shows CPU too (a busy remote PC lags), but asks for the opposite of cpu-idle: keep using the session.
        var screenRun = p.Id == "screen-slow";
        idleRun = p.Id == "cpu-idle" || screenRun;
        TileNonUnicast.Foreground = TileCpu.Foreground;
        Tile1Label.Text = idleRun ? "Whole PC: CPU busy" : "Broadcast/multicast packets per second";
        Tile1Hint.Text = screenRun ? "Near 100% makes the picture and clicks lag."
                       : idleRun ? "An idle PC usually sits under 5%. Includes Tracewright's own work, which the result leaves out."
                                 : "A typical PC sees under 100. Above 1,000 slows Windows down.";
        Tile3Label.Text = screenRun ? "Keep working in the session while the check runs"
                        : idleRun ? "Please leave the PC alone until the check finishes" : "TCP retransmits per second";
        TileRetrans.FontSize = idleRun ? 13 : 28;
        TileRetrans.FontWeight = idleRun ? FontWeights.Normal : FontWeights.SemiBold;
        TileRetrans.Text = screenRun ? "Scroll, switch windows or play a video: only the seconds when the screen changes are judged."
                         : idleRun ? "Keyboard and mouse use is noted, because it means the PC wasn't idle." : "–";
        RunTitle.Text = $"Investigating: {p.Title}";
        RunSubtitle.Text = $"Started {DateTime.Now:t} · {Environment.MachineName} · nothing on this PC is changed";
        StartButton.IsEnabled = RunAgainButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        Navigate("Run");
        progressTimer.Start();

        var progress = new Progress<RunEvent>(OnRunEvent);
        Func<ReportDocument, CancellationToken, Task<NarrationResult>>? narrate = null;
        try
        {
            narrate = new LocalNarration(ModelCatalog.Load(Path.Combine(contentDir, "models.yaml")), new ModelStore(ModelStore.DefaultRoot),
                Path.Combine(contentDir, "prompts", "narrate-v4.md")).NarrateAsync;
        }
        catch { }
        var orchestrator = new DiagnoseOrchestrator(new WindowsInventoryCollector(), new PdhCounterSampler(),
            new WindowsUptimeProvider(), RuleCatalog.CreateEngine(), new RunStore(RunStore.DefaultRoot, SecureDirectory.Ensure), contentDir,
            new WindowsAiCollector(Path.Combine(contentDir, "ai-catalog.yaml")), new WindowsTraceCollector(contentDir), narrate, new WindowsProcessCpuCollector(), new WindowsRemoteDisplayCollector());
        try
        {
            var token = cts.Token;
            await WindowsTraceCollector.CleanupOrphansAsync(token);
            var result = await Task.Run(() => orchestrator.RunAsync(new DiagnoseRequest(p.Id, depth), progress, token));
            if (showFindings)
            {
                ShowReport(result.Report, result.RunDir);
                Navigate("Findings");
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            RunSubtitle.Text = "Cancelled. Nothing was saved.";
            return null;
        }
        catch (Exception ex)
        {
            ShowError(ex);
            Navigate("Findings");
            return null;
        }
        finally
        {
            progressTimer.Stop();
            timedStep = null;
            cts.Dispose();
            cts = null;
            StartButton.IsEnabled = RunAgainButton.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => cts?.Cancel();

    private void OnRunEvent(RunEvent e)
    {
        switch (e.Kind)
        {
            case RunEventKind.StepStart:
                var running = new StepVm { Glyph = "\uE895", GlyphBrush = (Brush)FindResource("AccentBrush"), Text = e.Message + "…" };
                steps.Add(running);
                var duration = ParseSeconds(e.Message);
                if (duration is { } dur) { running.ProgressVisibility = Visibility.Visible; timedStep = (running, DateTime.Now, dur); }
                break;
            case RunEventKind.StepEnd:
                var step = steps.LastOrDefault(s => s.Glyph == "\uE895") ?? new StepVm();
                if (!steps.Contains(step)) steps.Add(step);
                step.Glyph = e.Warning ? "\uE7BA" : "\uE73E";
                step.GlyphBrush = (Brush)FindResource(e.Warning ? "WarnBrush" : "GoodBrush");
                step.Text = e.Message;
                step.Elapsed = e.Elapsed is { } t && t > TimeSpan.Zero ? FormatSpan(t) : "";
                step.ProgressVisibility = Visibility.Collapsed;
                if (timedStep?.Step == step) timedStep = null;
                if (e.Data is InventorySnapshot inv) live = new LiveMetrics(inv.Adapters);
                break;
            case RunEventKind.Tick when e.Data is SampleTick tick && live is not null:
                live.Add(tick);
                TileCpu.Text = $"{live.WorstCpuInterruptPercent:0.0} %";
                if (idleRun)
                {
                    TileNonUnicast.Text = $"{live.CpuTotalPercent:0.0} %";
                    DrawSpark(live.CpuHistory, 25);
                    break;
                }
                TileNonUnicast.Text = live.NonUnicastPps.ToString("#,0", CultureInfo.CurrentCulture);
                TileNonUnicast.Foreground = live.NonUnicastPps > 1000 ? (Brush)FindResource("BadBrush") : TileCpu.Foreground;
                TileRetrans.Text = live.RetransmitsPerSec.ToString("#,0", CultureInfo.CurrentCulture);
                DrawSpark(live.NonUnicastHistory, 1250);
                break;
        }
    }

    private void DrawSpark(IReadOnlyCollection<double> values, double floor)
    {
        if (values.Count < 2 || SparkHost.ActualWidth <= 0) return;
        // Pixel coordinates (no Stretch, which would rescale to min..max and turn a steady value into a full block).
        // Zero baseline, headroom above the peak, and never scaled below the 1,000 pkt/s threshold.
        double w = SparkHost.ActualWidth, h = SparkHost.ActualHeight, max = Math.Max(values.Max() * 1.25, floor);
        var step = w / (LiveMetrics.HistoryLength - 1);
        var pts = new PointCollection(values.Select((v, i) => new Point(i * step, h - v / max * h)))
        {
            new Point((values.Count - 1) * step, h), new Point(0, h),
        };
        Spark.Points = pts;
    }

    // ---------- findings ----------
    private void ShowReport(ReportDocument r, string runDir)
    {
        shown = (r, runDir);
        var v = Verdict.From(r.ExitCode);
        VerdictBanner.Visibility = Visibility.Visible;
        VerdictBanner.Background = ToneBrush(v.Tone);
        VerdictTitle.Text = v.Title;
        VerdictDetail.Text = v.Detail;
        var title = playbooks.FirstOrDefault(p => p.Id == r.Symptom)?.Title ?? r.Symptom;
        FindingsMeta.Text = $"{title} · {RunId.ToLocalTime(r.RunId):g} · {CultureInfo.CurrentCulture.TextInfo.ToTitleCase(r.Depth)} · run {r.RunId}";
        // The verdict banner already says "too soon" for exit 40; the note is for capped findings.
        GateNote.Visibility = r.Machine.PreGate && r.ExitCode != ExitCodes.GateNotMet ? Visibility.Visible : Visibility.Collapsed;
        GateNoteText.Text = $"This ran {Minutes(TimeSpan.FromMinutes(r.Machine.UptimeMinutes))} after the PC started or woke up, so confidence is capped. Run again after {r.Machine.GateMinutes:0} minutes to confirm.";
        // A model-written explanation only; the template would repeat the cards below.
        if (r.Narration is { Source: not NarrationSource.Template } n)
        {
            NarrationCard.Visibility = Visibility.Visible;
            NarrationText.Text = n.Narrative;
            NarrationMeta.Text = $"Written by the local model {n.ModelId} from the evidence above and checked against it (every number and name). The verdict comes from Tracewright's rules, not the model.";
        }
        else NarrationCard.Visibility = Visibility.Collapsed;
        FindingCards.ItemsSource = r.Findings.Select(f => new FindingVm(f, ToneBrush(f.Kind == FindingKind.Cause ? Tone.Bad : Tone.Warn), r.Processes)).ToArray();
        GapsList.ItemsSource = r.Gaps;
        if (r.Ai is { Unavailable: null } ai)
        {
            AiRunCard.Visibility = Visibility.Visible;
            AiRunTitle.Text = ai.Workloads.Count == 0 ? "AI workloads during this run: none found"
                : $"AI workloads during this run: {ai.Workloads.Count} · CPU {ai.TotalCpuPercent:0.#}% of the PC · {Size(ai.TotalMemoryUsedBytes)} RAM";
            AiRunList.ItemsSource = ai.Workloads.Take(6).Select(w => $"{w.App} ({AiKinds.Label(w.Kind)}): CPU {w.CpuPercent:0.#}%, {Size(w.MemoryBytes)}" +
                (w.AcceleratorPercent > 0 ? $", GPU/NPU {w.AcceleratorPercent:0.#}%" : "") + (w.CloudServices.Count > 0 ? $", talks to {string.Join(", ", w.CloudServices)}" : "")).ToArray();
        }
        else AiRunCard.Visibility = Visibility.Collapsed;
        // Who used the CPU during the run (cpu-idle): useful on a healthy result too ("what is that fan noise?").
        if (r.Symptom == "cpu-idle" && r.Processes is { Unavailable: null } ps)
        {
            ProcRunCard.Visibility = Visibility.Visible;
            ProcRunTitle.Text = $"Busiest processes during this run · all together {ps.TotalCpuPercent:0.#}% of the PC" +
                (ps.UserActiveSeconds is > 0 and var act ? $" · keyboard/mouse used for {act} s" : "");
            var busy = ps.Top.Where(p => p.Cores >= 0.005).Take(5).Select(p =>
                $"{Idle001BusyProcess.Label(p)}: {p.Cores:0.###} of a core ({p.CpuPercent:0.##}% of the PC)").ToArray();
            ProcRunList.ItemsSource = busy.Length > 0 ? busy : ["Nothing used even half a percent of one core."];
        }
        else if (r.Remote is { Unavailable: null } rem)
        {
            // Remote session numbers, healthy or not: they are what the verdict was judged on.
            ProcRunCard.Visibility = Visibility.Visible;
            var s = rem.Primary;
            ProcRunTitle.Text = s is null ? "Remote session during this run: none found on this PC" : $"Remote session during this run ({s.Instance})";
            ProcRunList.ItemsSource = s is null
                ? new[] { "Open Tracewright inside your Cloud PC or remote desktop session and run the check there." }
                : s.ActiveSeconds == 0
                ? new[]
                {
                    "Picture quality and dropped frames: not judged, because the screen hardly changed during the check.",
                    $"Connection: {(s.Udp ? "UDP" : "TCP only")}" + (s.RttMs > 0 ? $" · round trip {s.RttMs:0} ms" : ""),
                }
                : new[]
                {
                    $"Picture quality while the screen changed: {s.FrameQuality:0}% (100% = as sharp as the original)",
                    $"Frames: {s.InputFps:0.#} drawn per second, {s.OutputFps:0.#} sent to your device",
                    $"Frames dropped per second: {s.SkippedNetwork:0.#} connection · {s.SkippedServer:0.#} remote PC too busy · {s.SkippedClient:0.#} your device too slow",
                    $"Connection: {(s.Udp ? "UDP" : "TCP only")}" + (s.RttMs > 0 ? $" · round trip {s.RttMs:0} ms" : "") +
                        (s.BandwidthKbps > 0 ? $" · about {s.BandwidthKbps / 1000:0.#} Mbit/s" : ""),
                    s.InputDelayP95Ms is { } d ? $"Click/typing delay (95th percentile): {d:0} ms" : "Click/typing delay: not measured",
                    $"Screen changed during {s.ActiveSeconds} of {rem.WindowSeconds:0} seconds",
                };
        }
        else ProcRunCard.Visibility = Visibility.Collapsed;
        if (r.Trace is { } tr && (tr.DpcIsr is not null || tr.Packets is not null))
        {
            TraceCard.Visibility = Visibility.Visible;
            TraceTitle.Text = $"Kernel trace · {tr.WindowSeconds:0} s";
            TraceDrivers.ItemsSource = tr.DpcStacks is { DpcIsrSamples: > 0 } st
                ? st.Modules.Where(m => !Cpu001DpcHog.Dispatchers.Contains(m.Module)).Take(5).Select(m =>
                    $"{m.Module}: on {m.InclusivePercentOfDpcIsr:0.#}% of interrupt-time stacks, up to {m.WorstCpuPercent:0.##}% of CPU {m.WorstCpu}").ToArray()
                : tr.DpcIsr is null ? new[] { "Not captured" }
                : tr.DpcIsr.Drivers.Where(d => d.Count > 0).Take(5).Select(d =>
                    $"{d.Module}: {d.WorstCpuPercent:0.##}% of CPU {d.WorstCpu} (longest single call {d.LongestUs:0} µs)" +
                    (Cpu001DpcHog.Dispatchers.Contains(d.Module) ? " · Windows dispatch: runs other drivers' work" : "")).DefaultIfEmpty("No DPC/ISR activity recorded").ToArray();
            TraceSources.ItemsSource = tr.Packets is null ? new[] { "Not captured: " + string.Join("; ", tr.Notes) }
                : tr.Packets.Sources.Take(5).Select(s => $"{s.Source} ({s.Protocol}): {s.Pps:#,0.#} packets/s, {s.SharePercent:0.#}% of all broadcast/multicast")
                    .DefaultIfEmpty($"No broadcast/multicast received ({tr.Packets.UnicastPps:#,0.#} normal packets/s)").ToArray();
        }
        else TraceCard.Visibility = Visibility.Collapsed;
        GapsCard.Visibility = r.Gaps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenFolderButton.Visibility = CopyJsonButton.Visibility = ExportButton.Visibility = Visibility.Visible;
        LoadFixes(runDir);
    }

    // ---------- local model ----------
    private sealed record ModelOption(string? Id, string Label);

    private void RefreshModels()
    {
        try
        {
            var cat = ModelCatalog.Load(Path.Combine(contentDir, "models.yaml"));
            var store = new ModelStore(ModelStore.DefaultRoot);
            var options = new List<ModelOption> { new(null, "None: built-in summaries (no download)") };
            options.AddRange(cat.Models.Select(m => new ModelOption(m.Id,
                $"{m.Title} · {m.SizeBytes / 1e9:0.0} GB{(store.Installed(m) ? " · installed" : "")}{(m.Id == cat.Default ? " · recommended" : "")}")));
            ModelChoice.ItemsSource = options;
            var sel = store.Selected is { } s && cat.Models.Any(m => m.Id == s && store.Installed(m)) ? s : null;
            ModelChoice.SelectedItem = options.First(o => o.Id == sel);
            ModelText.Text = sel is null
                ? "Findings come from Tracewright's rules either way. A local model can add a short explanation in plain words; it runs on this PC only and is checked against the evidence."
                : $"Explanations are written on this PC by {cat.Get(sel).Title} after the rules decide, and every number and name is checked against the evidence.";
        }
        catch (Exception ex) { ModelInfo.Visibility = Visibility.Collapsed; Debug.WriteLine(ex); }
    }

    private async void ModelApply_Click(object sender, RoutedEventArgs e)
    {
        if (ModelChoice.SelectedItem is not ModelOption o) return;
        var cat = ModelCatalog.Load(Path.Combine(contentDir, "models.yaml"));
        var store = new ModelStore(ModelStore.DefaultRoot);
        if (o.Id is null) { store.Select(null); RefreshModels(); return; }
        var m = cat.Get(o.Id);
        if (!store.Installed(m) &&
            MessageBox.Show(this, $"Download {m.Title} ({m.SizeBytes / 1e9:0.0} GB) and the llama.cpp runtime?\n\nLicense: {m.License}\nThe files are checked against a pinned SHA-256 before they are used.",
                "Download model?", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        ModelApply.IsEnabled = ModelChoice.IsEnabled = StartButton.IsEnabled = false;
        try
        {
            Directory.CreateDirectory(store.Root);
            SecureDirectory.Ensure(store.Root);
            var log = new Progress<string>(s => ModelText.Text = s.Trim());
            await Task.Run(() => LocalNarration.PullAsync(cat, store, m, log, CancellationToken.None));
            store.Select(m.Id);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Model not installed", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { ModelApply.IsEnabled = ModelChoice.IsEnabled = StartButton.IsEnabled = true; RefreshModels(); }
    }

    // ---------- fix & verify ----------
    private void LoadFixes(string? runDir)
    {
        try { fixes = runDir is null ? null : RunFixes.Load(runDir); }
        catch { fixes = null; }
        ReviewFixesButton.Visibility = fixes is { Proposals.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        RenderFixes();
    }

    private void ReviewFixes_Click(object sender, RoutedEventArgs e) => Navigate("Fix");

    private void RenderFixes()
    {
        if (fixes is null)
        {
            FixMeta.Text = "Run a diagnosis first. Fixes for its findings appear here.";
            FixRows.ItemsSource = null;
            VerifyCard.Visibility = Visibility.Collapsed;
            return;
        }
        FixMeta.Text = fixes.Proposals.Count == 0
            ? $"Run {fixes.RunId}: no findings to fix."
            : $"Run {fixes.RunId}. Nothing changes until you click Apply. Every change is recorded with the original setting and can be undone here.";
        FixRows.ItemsSource = fixes.Proposals.Select(p => new FixRowVm(p, fixes.Journal.LastOrDefault(j => j.FixId == p.FixId),
            ToneBrush(Tone.Good), ToneBrush(Tone.Bad), (Brush)FindResource("AccentBrush"), (Brush)FindResource("SubtleBrush"))).ToArray();
        RenderVerify();
    }

    private void RenderVerify()
    {
        if (fixes?.LastAppliedAt is not { } applied) { VerifyCard.Visibility = Visibility.Collapsed; return; }
        VerifyCard.Visibility = Visibility.Visible;
        double gate = 15;
        try { gate = RuleThresholds.Load(Path.Combine(contentDir, "rules.yaml")).Gate.Minutes; } catch { }
        var block = Verifier.GateBlock(new WindowsUptimeProvider().Uptime, applied, DateTimeOffset.Now, gate);
        VerifyButton.IsEnabled = block is null && cts is null;
        if (VerifyChanges.ItemsSource is not null) return; // a result from this session is on screen
        var verifyFile = Path.Combine(fixes.RunDir, "verify.json");
        if (block is null && File.Exists(verifyFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(verifyFile));
                VerifyText.Text = "Last check: " + doc.RootElement.GetProperty("summary").GetString();
                return;
            }
            catch { }
        }
        VerifyText.Text = block ?? "Ready. Tracewright re-runs the same check and compares before and after.";
    }

    private async void ApplyFix_Click(object sender, RoutedEventArgs e)
    {
        if (fixes is null || (sender as FrameworkElement)?.Tag is not string id) return;
        var p = fixes.Find(id);
        var msg = $"{p.Title}\n\n{p.Why}\n\n" + (p.ResetsNetwork ? "The network connection on this adapter drops for a few seconds.\n\n" : "") +
                  "Tracewright records the current setting first, so you can undo this from this page at any time.";
        if (MessageBox.Show(this, msg, "Apply fix?", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var dir = fixes.RunDir;
        try
        {
            var r = await Task.Run(() => new FixEngine(WindowsFixActions.All).ApplyAsync(dir, p, true, () => DateTimeOffset.Now, CancellationToken.None));
            if (r.Status != FixStatus.Applied) MessageBox.Show(this, r.Error ?? "The fix did not apply.", "Not applied", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Not applied", MessageBoxButton.OK, MessageBoxImage.Warning); }
        VerifyChanges.ItemsSource = null;
        LoadFixes(dir);
    }

    private async void RevertFix_Click(object sender, RoutedEventArgs e)
    {
        if (fixes is null || (sender as FrameworkElement)?.Tag is not string id) return;
        var dir = fixes.RunDir;
        try
        {
            var r = await Task.Run(() => new FixEngine(WindowsFixActions.All).RevertAsync(dir, id, () => DateTimeOffset.Now, CancellationToken.None));
            if (r.Status != FixStatus.Reverted) MessageBox.Show(this, r.Error ?? "Undo failed.", "Undo failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Undo failed", MessageBoxButton.OK, MessageBoxImage.Warning); }
        LoadFixes(dir);
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        if (fixes is null) return;
        var before = fixes;
        var p = playbooks.FirstOrDefault(x => x.Id == before.Symptom);
        if (p is null) return;
        var after = await RunAsync(p, p.Durations.ContainsKey(before.Depth) ? before.Depth : p.Durations.Keys.First(), showFindings: false);
        if (after is null) return;
        var result = Verifier.Compare(before.Findings, after.Findings);
        File.WriteAllText(Path.Combine(before.RunDir, "verify.json"), JsonSerializer.Serialize(
            new { run = before.RunId, afterRun = after.RunId, verdict = result.Verdict.ToString(), result.Summary, result.Changes }, TracewrightJson.Options));
        VerifyChanges.ItemsSource = result.Changes.Select(ch =>
            $"{ch.RuleId}: {ch.Metric}: {ch.Before:0.##} → {(ch.After is { } a ? a.ToString("0.##") : "no longer flagged")}").ToArray();
        VerifyText.Text = result.Summary + (result.Verdict == VerifyVerdict.Worse ? " Use Undo above." : "") + $" (re-run {after.RunId})";
        LoadFixes(before.RunDir);
        Navigate("Fix");
    }

    private void ShowError(Exception ex)
    {
        shown = null;
        var v = Verdict.From(ExitCodes.ForException(ex));
        VerdictBanner.Visibility = Visibility.Visible;
        VerdictBanner.Background = ToneBrush(v.Tone);
        VerdictTitle.Text = v.Title;
        VerdictDetail.Text = $"{v.Detail}\n{ex.Message}";
        FindingsMeta.Text = "";
        GateNote.Visibility = Visibility.Collapsed;
        FindingCards.ItemsSource = null;
        GapsCard.Visibility = Visibility.Collapsed;
        AiRunCard.Visibility = ProcRunCard.Visibility = Visibility.Collapsed;
        TraceCard.Visibility = Visibility.Collapsed;
        OpenFolderButton.Visibility = CopyJsonButton.Visibility = ExportButton.Visibility = Visibility.Collapsed;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (shown is { } s && Directory.Exists(s.RunDir))
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{s.RunDir}\"") { UseShellExecute = false });
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (shown is not { } s || !Directory.Exists(s.RunDir)) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export run for sharing",
            FileName = $"{Path.GetFileName(s.RunDir)}-redacted.zip",
            Filter = "Zip archive (*.zip)|*.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var r = RunExport.Create(s.RunDir, dlg.FileName);
            MessageBox.Show(this, $"Saved {Path.GetFileName(r.ZipPath)}.\n\n{r.AddressesRedacted} IP and {r.MacsRedacted} MAC addresses were replaced (the device vendor part of each MAC is kept). Traces are not included.",
                "Exported", MessageBoxButton.OK, MessageBoxImage.Information);
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{r.ZipPath}\"") { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void CopyJson_Click(object sender, RoutedEventArgs e)
    {
        if (shown is { } s) Clipboard.SetText(JsonSerializer.Serialize(s.Report, TracewrightJson.Options));
    }

    // ---------- inventory ----------
    private async Task LoadInventoryAsync()
    {
        InventoryMeta.Text = "Reading drivers, minifilters and network filters…";
        InventoryGrid.ItemsSource = null;
        try
        {
            var snap = await Task.Run(() => new WindowsInventoryCollector().CollectAsync(CancellationToken.None));
            var rows = InventoryRows.From(snap);
            inventoryView = new ListCollectionView(rows.ToList()) { Filter = InventoryFilter };
            InventoryGrid.ItemsSource = inventoryView;
            InventoryMeta.Text = $"{snap.Drivers.Count} running drivers ({snap.Drivers.Count(d => d.ThirdParty)} third-party) · " +
                $"{snap.MiniFilters.Count} minifilters · {snap.Lwfs.Count} network filters · {snap.Adapters.Count} adapters. Click a column header to sort." +
                (snap.Unavailable.Count > 0 ? $"  Unavailable: {string.Join(", ", snap.Unavailable.Keys)}" : "");
        }
        catch (Exception ex) { InventoryMeta.Text = "Couldn't read the inventory: " + ex.Message; }
    }

    private bool InventoryFilter(object o)
    {
        if (o is not InventoryRow r) return false;
        if (ThirdPartyOnly.IsChecked == true && !r.ThirdParty) return false;
        if (InventoryLayer.SelectedIndex > 0 && r.Layer != (string)InventoryLayer.SelectedItem) return false;
        var q = InventorySearch.Text.Trim();
        return q.Length == 0 || new[] { r.Name, r.Vendor, r.Detail, r.Version }.Any(s => s.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void InventoryFilter_Changed(object sender, RoutedEventArgs e)
    {
        InventorySearchHint.Visibility = InventorySearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        inventoryView?.Refresh();
    }
    private void InventoryRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadInventoryAsync();

    // ---------- AI workloads ----------
    private bool aiLoaded;

    private async Task LoadAiAsync()
    {
        AiRefreshButton.IsEnabled = false;
        AiMeta.Text = "Measuring AI apps and agents for 10 seconds…";
        try
        {
            var snap = await Task.Run(() => new WindowsAiCollector(Path.Combine(contentDir, "ai-catalog.yaml"))
                .CollectAsync(TimeSpan.FromSeconds(10), CancellationToken.None));
            if (snap.Unavailable is { } why) { AiMeta.Text = "Couldn't measure AI workloads: " + why; return; }
            AiCount.Text = snap.Workloads.Count.ToString(CultureInfo.CurrentCulture);
            AiCpu.Text = $"{snap.TotalCpuPercent:0.#} %";
            AiRam.Text = Size(snap.TotalMemoryUsedBytes);
            AiGpu.Text = snap.Workloads.Count == 0 ? "–" : $"{snap.Workloads.Max(w => w.AcceleratorPercent):0.#} %";
            AiGrid.ItemsSource = snap.Workloads.Select(w => new AiRow(w)).ToArray();
            AiMeta.Text = snap.Workloads.Count == 0
                ? "No AI apps, agents or local models found running right now."
                : $"Measured over {snap.WindowSeconds:0} s at {DateTime.Now:t}. CPU % is a share of the whole PC ({snap.LogicalCpus} logical processors), like Task Manager.";
        }
        catch (Exception ex) { AiMeta.Text = "Couldn't measure AI workloads: " + ex.Message; }
        finally { AiRefreshButton.IsEnabled = true; }
    }

    private void AiRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadAiAsync();

    // ---------- history ----------
    private void LoadHistory()
    {
        var runs = RunHistory.Load(RunStore.DefaultRoot);
        HistoryGrid.ItemsSource = runs.Select(r => new HistoryRow(r, r.When,
            playbooks.FirstOrDefault(p => p.Id == r.Report.Symptom)?.Title ?? r.Report.Symptom,
            Verdict.From(r.Report.ExitCode).Title,
            r.Report.Findings.Count == 0 ? "–" : string.Join("; ", r.Report.Findings.Select(f => RuleExplanations.For(f).Headline)))).ToArray();
        HistoryMeta.Text = runs.Count == 0 ? "No investigations yet." : $"{runs.Count} past investigation(s) on this PC. Double-click one to open its findings.";
    }

    private void History_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (HistoryGrid.SelectedItem is not HistoryRow h) return;
        ShowReport(h.Run.Report, h.Run.RunDir);
        Navigate("Findings");
    }

    // ---------- helpers ----------
    private Brush ToneBrush(Tone t) => (Brush)FindResource(t switch { Tone.Good => "GoodBrush", Tone.Warn => "WarnBrush", _ => "BadBrush" });

    private static TimeSpan? ParseSeconds(string message)
    {
        var m = System.Text.RegularExpressions.Regex.Match(message, @"(\d+)s\b");
        return m.Success ? TimeSpan.FromSeconds(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)) : null;
    }

    private static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / 1073741824.0:0.0} GB" : $"{bytes / 1048576.0:#,0} MB";

    private static string Minutes(TimeSpan t) => (int)t.TotalMinutes == 1 ? "1 minute" : $"{(int)t.TotalMinutes} minutes";

    private static string FormatSpan(TimeSpan t) => t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h" :
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds:00} s" : $"{t.TotalSeconds:0.0} s";
}

public sealed record DepthOption(string Key, TimeSpan Duration)
{
    public override string ToString() => $"{CultureInfo.CurrentCulture.TextInfo.ToTitleCase(Key)} · about {Math.Ceiling(Duration.TotalMinutes):0} min" +
        (Key.Equals("quick", StringComparison.OrdinalIgnoreCase) ? " · counters only" : " · adds a kernel + packet trace");
}

public sealed class AiRow(AiWorkload w)
{
    public string App { get; } = w.App;
    public string Kind { get; } = AiKinds.Label(w.Kind);
    public double Cpu { get; } = w.CpuPercent;
    public double MemoryMb { get; } = w.MemoryBytes / 1048576.0;
    public double Accelerator { get; } = w.AcceleratorPercent;
    public double GpuMemoryMb { get; } = w.GpuMemoryBytes / 1048576.0;
    public string Cloud { get; } = w.CloudServices.Count == 0 ? "–" : string.Join(", ", w.CloudServices);
    public IReadOnlyList<string> Evidence { get; } = w.Evidence;
    public string Pids { get; } = "Process IDs: " + string.Join(", ", w.Pids);
}

public sealed record HistoryRow(PastRun Run, DateTime When, string Symptom, string Result, string Findings);

public sealed class FindingVm(Finding f, Brush tone, Tracewright.Core.Collectors.ProcessCpuSnapshot? processes = null)
{
    private readonly Explanation x = RuleExplanations.For(f, processes);
    public Brush ToneBrush { get; } = tone;
    public string KindLabel { get; } = f.Kind switch { FindingKind.Cause => "ROOT CAUSE", FindingKind.Contributing => "CONTRIBUTING", _ => "RULED OUT" };
    public string ConfidenceLabel { get; } = $"Confidence {f.Confidence} of 5 · rule {f.RuleId}";
    public string Headline => x.Headline;
    public string WhatItMeans => x.WhatItMeans;
    public IReadOnlyList<string> WhatToDo => x.WhatToDo;
    public IReadOnlyList<string> Evidence { get; } = f.Evidence.Select(i =>
        $"{i.Metric.Split('\\').LastOrDefault(s => s.Length > 0)}: {i.Value:#,0.##} (threshold {i.Threshold:#,0.##}) · {i.Source}").ToArray();
}

public sealed class StepVm : INotifyPropertyChanged
{
    private string glyph = "", text = "", elapsed = "";
    private Brush glyphBrush = Brushes.Gray;
    private double progress;
    private Visibility progressVisibility = Visibility.Collapsed;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, string name) { field = value; PropertyChanged?.Invoke(this, new(name)); }
    public string Glyph { get => glyph; set => Set(ref glyph, value, nameof(Glyph)); }
    public Brush GlyphBrush { get => glyphBrush; set => Set(ref glyphBrush, value, nameof(GlyphBrush)); }
    public string Text { get => text; set => Set(ref text, value, nameof(Text)); }
    public string Elapsed { get => elapsed; set => Set(ref elapsed, value, nameof(Elapsed)); }
    public double Progress { get => progress; set => Set(ref progress, value, nameof(Progress)); }
    public Visibility ProgressVisibility { get => progressVisibility; set => Set(ref progressVisibility, value, nameof(ProgressVisibility)); }
}
