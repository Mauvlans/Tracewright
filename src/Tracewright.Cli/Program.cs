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
var layer = new Option<string?>("--layer", "minifilter | ndis | drivers | adapters").FromAmong("minifilter", "ndis", "drivers", "adapters");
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
        "minifilter" => snap.MiniFilters, "ndis" => snap.Lwfs, "drivers" => drivers, "adapters" => snap.Adapters,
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
var depth = new Option<string>("--depth", () => "quick", "quick | standard").FromAmong("quick", "standard");
var diagnose = new Command("diagnose", "Collect evidence for a symptom and report root cause. Never changes the system.")
    { symptom, depth, json, nonInteractive };
diagnose.SetHandler(async ctx =>
{
    if (!RequireAdmin(ctx)) return;
    var asJson = ctx.ParseResult.GetValueForOption(json);
    var log = asJson ? Console.Error : Console.Out;
    var logAnsi = !asJson && ansi; // --json: plain progress on stderr (VT was only negotiated for stdout)
    var orchestrator = new DiagnoseOrchestrator(new WindowsInventoryCollector(), new PdhCounterSampler(),
        new WindowsUptimeProvider(), RuleCatalog.CreateEngine(), new RunStore(RunStore.DefaultRoot, SecureDirectory.Ensure), contentDir,
        new WindowsAiCollector(Path.Combine(contentDir, "ai-catalog.yaml")));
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
            new DiagnoseRequest(ctx.ParseResult.GetValueForOption(symptom)!, ctx.ParseResult.GetValueForOption(depth)!),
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

var root = new RootCommand("Tracewright: symptom-to-root-cause troubleshooting for Windows.") { inventory, diagnose, aiCmd, playbooks };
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
        foreach (var a in s.Adapters) Console.WriteLine($"  {a.Name,-28} {(a.Up ? "up" : "down"),-5} {(a.Physical ? "physical" : "virtual"),-9} {a.Description}");
    }
    if (layer is null or "ndis")
    {
        Console.WriteLine("NDIS FILTERS (LWF)");
        foreach (var b in s.Lwfs) Console.WriteLine($"  {b.Adapter,-28} {(b.Enabled ? "enabled" : "disabled"),-9} {b.ComponentId,-24} {b.DisplayName}");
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
