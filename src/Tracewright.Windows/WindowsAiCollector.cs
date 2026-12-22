using System.Diagnostics;
using System.Text.Json;
using Tracewright.Core.Ai;
using Tracewright.Core.Playbooks;

namespace Tracewright.Windows;

/// <summary>Finds AI workloads from process names, loaded AI libraries, listening ports and (optionally) the names of
/// cloud AI services each process is connected to. Measures CPU, memory and GPU/NPU over the window. Reads no content.</summary>
public sealed class WindowsAiCollector(string catalogPath, bool cloudDetection = true) : IAiCollector
{
    public async Task<AiSnapshot> CollectAsync(TimeSpan window, CancellationToken ct)
    {
        var cpus = Environment.ProcessorCount;
        var ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        try
        {
            var catalog = AiCatalog.Load(catalogPath);
            var cpu0 = CpuTimes();
            var clock = Stopwatch.StartNew();
            var gpuTask = SampleGpuAsync(window, ct);
            await Task.Delay(window, ct);
            var gpu = await gpuTask;
            var cpu1 = CpuTimes();
            var elapsed = clock.Elapsed.TotalSeconds;

            var net = await NetAsync(catalog, ct);
            var services = await ServicesByPidAsync(ct);
            var facts = new List<ProcessFacts>();
            var usage = new Dictionary<int, ProcessUsage>();
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        string? path = null; var modules = new List<string>();
                        try { foreach (ProcessModule m in p.Modules) { modules.Add(m.FileName); m.Dispose(); } path = modules.FirstOrDefault(); }
                        catch { /* protected / exited / 32-bit: name, ports and connections still count */ }
                        facts.Add(new ProcessFacts(p.Id, p.ProcessName, path, modules,
                            net.ListeningPorts.GetValueOrDefault(p.Id, []), net.RemoteHosts.GetValueOrDefault(p.Id, []),
                            services.GetValueOrDefault(p.Id)));
                        var cpuPct = cpu0.TryGetValue(p.Id, out var a) && cpu1.TryGetValue(p.Id, out var b) && elapsed > 0
                            ? (b - a).TotalSeconds / (elapsed * cpus) * 100 : 0;
                        var g = gpu.GetValueOrDefault(p.Id);
                        usage[p.Id] = new ProcessUsage(Math.Max(0, cpuPct), SafeWorkingSet(p), g.AcceleratorPercent, (long)g.DedicatedBytes);
                    }
                    catch (InvalidOperationException) { /* exited */ }
                }
            }
            var workloads = AiClassifier.WithUsage(AiClassifier.Classify(catalog, facts, Environment.ProcessId, cloudDetection), usage);
            return new AiSnapshot(workloads, Math.Round(elapsed, 1), cpus, ram, cloudDetection, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new AiSnapshot([], window.TotalSeconds, cpus, ram, cloudDetection, ex.Message); }
    }

    /// <summary>Running services per host process (for svchost naming). Best effort: empty on failure.</summary>
    private static async Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> ServicesByPidAsync(CancellationToken ct)
    {
        try
        {
            var json = await ProcessRunner.PowerShellAsync(
                "Get-CimInstance Win32_Service -Filter \"State='Running'\" | Select-Object ProcessId,DisplayName | ConvertTo-Json -Compress", ct);
            using var doc = JsonDocument.Parse(json);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToArray() : [doc.RootElement];
            return items.Where(o => o.TryGetProperty("ProcessId", out var id) && id.ValueKind == JsonValueKind.Number &&
                                    o.TryGetProperty("DisplayName", out var n) && n.ValueKind == JsonValueKind.String)
                .GroupBy(o => o.GetProperty("ProcessId").GetInt32())
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(o => o.GetProperty("DisplayName").GetString()!).ToArray());
        }
        catch (OperationCanceledException) { throw; }
        catch { return new Dictionary<int, IReadOnlyList<string>>(); }
    }

    private static Dictionary<int, TimeSpan> CpuTimes()
    {
        var d = new Dictionary<int, TimeSpan>();
        foreach (var p in Process.GetProcesses())
            using (p) { try { d[p.Id] = p.TotalProcessorTime; } catch { } }
        return d;
    }

    private static long SafeWorkingSet(Process p) { try { return p.WorkingSet64; } catch { return 0; } }

    private static async Task<IReadOnlyDictionary<int, (double AcceleratorPercent, double DedicatedBytes)>> SampleGpuAsync(TimeSpan window, CancellationToken ct)
    {
        try
        {
            var series = await new PdhCounterSampler().SampleAsync(
                [new CounterSpec(GpuInstances.EngineCounter, "none"), new CounterSpec(GpuInstances.DedicatedMemoryCounter, "none")],
                window, TimeSpan.FromSeconds(1), null, ct);
            return GpuInstances.PerProcess(series);
        }
        catch (OperationCanceledException) { throw; }
        catch { return new Dictionary<int, (double, double)>(); } // no GPU counters (e.g. basic display adapter)
    }

    private async Task<NetFacts> NetAsync(AiCatalog catalog, CancellationToken ct)
    {
        var resolved = cloudDetection ? await ResolveCatalogDomainsAsync(catalog, ct) : [];
        var dnsPart = cloudDetection ? "Get-DnsClientCache | Select-Object Entry,Data,@{n='Type';e={[int]$_.Type}}" : "@()";
        var json = await ProcessRunner.PowerShellAsync(
            "$t = @(Get-NetTCPConnection | Select-Object LocalPort,RemoteAddress,@{n='State';e={[int]$_.State}},OwningProcess); " +
            $"$d = @({dnsPart}); @{{tcp=$t; dns=$d}} | ConvertTo-Json -Depth 3 -Compress", ct);
        using var doc = JsonDocument.Parse(json);
        string Raw(string name) => doc.RootElement.TryGetProperty(name, out var v) ? v.GetRawText() : "[]";
        return NetParsers.Parse(Raw("tcp"), Raw("dns"), resolved);
    }

    /// <summary>Forward-resolves only the catalog's own (non-wildcard) AI domains, 2 s budget. No other lookups.</summary>
    private static async Task<List<(string Name, string Ip)>> ResolveCatalogDomainsAsync(AiCatalog catalog, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        var tasks = catalog.Cloud.Select(c => c.Domain).Where(d => !d.Contains('*')).Distinct().Select(async d =>
        {
            try { return (await System.Net.Dns.GetHostAddressesAsync(d, cts.Token)).Select(ip => (d, ip.ToString())).ToArray(); }
            catch { return []; }
        });
        return (await Task.WhenAll(tasks)).SelectMany(x => x).ToList();
    }
}
