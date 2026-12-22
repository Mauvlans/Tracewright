using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using Tracewright.Core.Report;

namespace Tracewright.Core.Reasoning;

/// <summary>Runs the selected local model for one narration: starts llama-server bound to 127.0.0.1 on a free port,
/// narrates, and stops it, so the model only holds RAM for the narration step (spec §9). Any failure falls back to the
/// template; narration can never fail a run.</summary>
public sealed class LocalNarration(ModelCatalog catalog, ModelStore store, string promptPath)
{
    public string? ActiveModelId => store.Selected is { } id && catalog.Models.Any(m => m.Id == id) ? id : null;

    public async Task<NarrationResult> NarrateAsync(ReportDocument report, CancellationToken ct)
    {
        var prompt = File.ReadAllText(promptPath);
        if (ActiveModelId is not { } id) return await new Narrator(null, prompt).NarrateAsync(report, ct);
        var m = catalog.Get(id);
        if (!store.Installed(m) || !store.RuntimeInstalled(catalog.Runtime))
            return (await new Narrator(null, prompt).NarrateAsync(report, ct)) with { Rejections = [$"model {id} is selected but not installed; run: tw model pull {id}"] };
        Process? server = null;
        try
        {
            var port = FreePort();
            var exe = Path.Combine(store.RuntimeDir(catalog.Runtime), OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server");
            var threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            // Measured on an i9-12900H, 4 threads, Qwen3-4B (docs/verification/M5.md): the default repacked weights double the
            // footprint (5.3 GB peak working set). --no-repack runs from the memory-mapped file: 2.9 GB peak, 0.6 GB private,
            // about 9% slower. A 2048 context with an 8-bit KV cache is enough for the facts (≤ ~1k tokens) plus the reply.
            var psi = new ProcessStartInfo(exe, $"-m \"{store.ModelPath(m)}\" --threads {threads} -c 2048 -b 512 -ub 256 -ctk q8_0 -ctv q8_0 -fa on --no-repack " +
                $"--host 127.0.0.1 --port {port} --no-webui")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            };
            server = Process.Start(psi) ?? throw new InvalidOperationException("could not start llama-server");
            server.OutputDataReceived += (_, _) => { };
            server.ErrorDataReceived += (_, _) => { };
            server.BeginOutputReadLine();
            server.BeginErrorReadLine();
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            var endpoint = new Uri($"http://127.0.0.1:{port}/");
            var ready = false;
            for (var i = 0; i < 240 && !ready && !server.HasExited; i++)
            {
                try { ready = (await http.GetAsync(new Uri(endpoint, "health"), ct)).IsSuccessStatusCode; } catch (HttpRequestException) { }
                if (!ready) await Task.Delay(500, ct);
            }
            if (!ready) throw new TimeoutException("the model did not load within 2 minutes");
            return await new Narrator(new OpenAiCompatModel(http, endpoint, id, m.Extra), prompt).NarrateAsync(report, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (await new Narrator(null, prompt).NarrateAsync(report, ct)) with { ModelId = id, Rejections = ["model could not run: " + ex.Message] };
        }
        finally
        {
            if (server is { HasExited: false })
            {
                try { server.Kill(true); server.WaitForExit(10_000); } catch { } // the model's RAM is released before the run ends
            }
            server?.Dispose();
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>tw model pull: runtime (once) + model, both hash-verified before they are used.</summary>
    public static async Task PullAsync(ModelCatalog catalog, ModelStore store, ModelEntry m, IProgress<string> log, CancellationToken ct)
    {
        Directory.CreateDirectory(store.Root);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Tracewright");
        if (!store.RuntimeInstalled(catalog.Runtime))
        {
            log.Report($"Downloading llama.cpp {catalog.Runtime.Version} ({catalog.Runtime.SizeBytes / 1e6:0} MB)...");
            var zip = Path.Combine(store.Root, "llama.cpp.zip");
            await ModelStore.DownloadVerifiedAsync(http, catalog.Runtime.Url, catalog.Runtime.Sha256, zip, null, ct);
            var dir = store.RuntimeDir(catalog.Runtime);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            ZipFile.ExtractToDirectory(zip, dir);
            File.Delete(zip);
            File.WriteAllText(Path.Combine(dir, ".verified"), catalog.Runtime.Sha256);
        }
        if (!store.Installed(m))
        {
            log.Report($"Downloading {m.Title} ({m.SizeBytes / 1e9:0.0} GB, license: {m.License})...");
            var last = -1;
            await ModelStore.DownloadVerifiedAsync(http, m.Url, m.Sha256, store.ModelPath(m),
                new Progress<(long Done, long? Total)>(p =>
                {
                    var pct = (int)(p.Done * 100 / Math.Max(1, p.Total ?? m.SizeBytes));
                    if (pct / 10 != last / 10) { last = pct; log.Report($"  {pct}%"); }
                }), ct);
            File.WriteAllText(store.ModelPath(m) + ".verified", m.Sha256);
        }
        log.Report($"{m.Title} is installed and verified.");
    }
}
