namespace Tracewright.Core.Ai;

public static class AiClassifier
{
    /// <summary>Counts a process as AI only on evidence: catalog name, loaded AI runtime, a distinctive model-server
    /// port, or (when enabled) a connection to a known cloud AI service. Tracewright itself and System/Idle are excluded.</summary>
    public static IReadOnlyList<AiWorkload> Classify(AiCatalog c, IEnumerable<ProcessFacts> processes, int selfPid, bool cloudDetection)
    {
        var byApp = new Dictionary<string, (AiKind Kind, List<int> Pids, List<string> Evidence, SortedSet<string> Cloud)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in processes)
        {
            if (p.Pid is 0 or 4 || p.Pid == selfPid) continue;
            var name = StripExe(p.Name);
            var evidence = new List<string>();
            AiKind? kind = null;
            var app = name;
            if (name.Equals("svchost", StringComparison.OrdinalIgnoreCase) && p.Services is { Count: > 0 } svcs)
                app = "Windows service: " + string.Join(", ", svcs.Order(StringComparer.OrdinalIgnoreCase));

            var entry = c.Apps.FirstOrDefault(a => a.Processes.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)));
            if (entry is not null)
            {
                app = entry.Name; kind = AiCatalog.ParseKind(entry.Kind);
                evidence.Add($"process name {name}.exe is {entry.Name}");
            }
            foreach (var port in p.ListeningPorts.Distinct())
                if (c.Ports.FirstOrDefault(x => x.Port == port) is { } pe && (pe.Classify || kind is not null))
                {
                    evidence.Add($"listens on port {port} ({pe.Label})");
                    kind ??= AiKind.ModelServer;
                }
            foreach (var r in c.Runtimes)
            {
                var hit = p.Modules.Select(FileName).FirstOrDefault(m => Glob(r.Library, m));
                if (hit is null) continue;
                evidence.Add($"loads {r.Label} ({hit})");
                kind ??= AiKind.RuntimeUser;
            }
            var cloud = new SortedSet<string>(StringComparer.Ordinal);
            if (cloudDetection)
                foreach (var host in p.RemoteHosts.Distinct(StringComparer.OrdinalIgnoreCase))
                    if (c.Cloud.FirstOrDefault(d => DomainMatches(d.Domain, host)) is { } ce)
                    {
                        cloud.Add(ce.Label);
                        evidence.Add($"connected to an address of {host} ({ce.Label})");
                        kind ??= AiKind.CloudClient;
                    }
            if (kind is null) continue;
            if (app.StartsWith("Windows service: ", StringComparison.Ordinal)) evidence.Insert(0, $"svchost.exe runs {app[17..]}");

            if (!byApp.TryGetValue(app, out var acc)) byApp[app] = acc = (kind.Value, [], [], new(StringComparer.Ordinal));
            acc.Pids.Add(p.Pid);
            foreach (var e in evidence) if (!acc.Evidence.Contains(e)) acc.Evidence.Add(e);
            acc.Cloud.UnionWith(cloud);
        }
        return byApp.Select(kv => new AiWorkload(kv.Key, kv.Value.Kind, kv.Value.Pids.Order().ToArray(), kv.Value.Evidence,
            kv.Value.Cloud.ToArray(), 0, 0, 0, 0)).OrderBy(w => w.App, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Adds measured usage (per pid) to each workload.</summary>
    public static IReadOnlyList<AiWorkload> WithUsage(IReadOnlyList<AiWorkload> workloads, IReadOnlyDictionary<int, ProcessUsage> usage) =>
        workloads.Select(w =>
        {
            var u = w.Pids.Select(p => usage.GetValueOrDefault(p)).OfType<ProcessUsage>().ToArray();
            return w with
            {
                CpuPercent = Math.Round(u.Sum(x => x.CpuPercent), 1),
                MemoryBytes = u.Sum(x => x.MemoryBytes),
                AcceleratorPercent = Math.Round(Math.Min(100, u.Sum(x => x.AcceleratorPercent)), 1),
                GpuMemoryBytes = u.Sum(x => x.GpuMemoryBytes),
            };
        }).OrderByDescending(w => w.CpuPercent + w.AcceleratorPercent).ThenBy(w => w.App, StringComparer.OrdinalIgnoreCase).ToArray();

    public static bool DomainMatches(string pattern, string host)
    {
        host = host.TrimEnd('.');
        return pattern.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase) && host.Length > pattern.Length - 1
            : host.Equals(pattern, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Glob(string pattern, string file)
    {
        var star = pattern.IndexOf('*');
        if (star < 0) return file.Equals(pattern, StringComparison.OrdinalIgnoreCase);
        var (pre, post) = (pattern[..star], pattern[(star + 1)..]);
        return file.Length >= pre.Length + post.Length && file.StartsWith(pre, StringComparison.OrdinalIgnoreCase) &&
            file.EndsWith(post, StringComparison.OrdinalIgnoreCase);
    }

    // Windows paths, parsed the same on any OS (Path.GetFileName ignores '\\' on Linux test runners).
    private static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    private static string StripExe(string n) => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
}
