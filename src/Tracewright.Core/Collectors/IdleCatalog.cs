using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Tracewright.Core.Collectors;

public sealed record IdleEntry
{
    public List<string> Match { get; init; } = [];
    public string What { get; init; } = "";
    public string Kind { get; init; } = "other";
    public string Advice { get; init; } = "";
    public bool Temporary => Kind == "maintenance";
}

/// <summary>Known background CPU users (content/idle-catalog.yaml). Matches a process by name, or by a service it hosts.</summary>
public sealed class IdleCatalog
{
    public static readonly string[] Kinds = ["maintenance", "security", "sync", "memory", "other"];
    public IReadOnlyList<IdleEntry> Entries { get; }
    private IdleCatalog(IReadOnlyList<IdleEntry> e) => Entries = e;

    public static IdleCatalog Empty { get; } = new([]);

    public static IdleCatalog Load(string path)
    {
        if (!File.Exists(path)) return Empty;
        var doc = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance).Build()
            .Deserialize<Dictionary<string, List<IdleEntry>>>(File.ReadAllText(path));
        var entries = doc?.GetValueOrDefault("entries") ?? [];
        foreach (var e in entries)
            if (e.Match.Count == 0 || string.IsNullOrWhiteSpace(e.What) || !Kinds.Contains(e.Kind))
                throw new InvalidDataException($"idle-catalog entry '{e.What}' needs match, what and a kind of {string.Join("/", Kinds)}.");
        return new(entries);
    }

    public ProcessCpuSnapshot Annotate(ProcessCpuSnapshot s) => s with
    {
        Top = s.Top.Select(p => Find(p) is { } e ? p with { KnownAs = e.What, Kind = e.Kind, Advice = e.Advice } : p).ToArray()
    };

    /// <summary>A service match wins over the host process name (svchost.exe itself is never catalogued).</summary>
    public IdleEntry? Find(ProcessCpu p)
    {
        var name = p.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p.Name[..^4] : p.Name;
        foreach (var svc in p.Services)
            if (Entries.FirstOrDefault(e => e.Match.Contains("svc:" + svc, StringComparer.OrdinalIgnoreCase)) is { } bySvc) return bySvc;
        return Entries.FirstOrDefault(e => e.Match.Contains(name, StringComparer.OrdinalIgnoreCase));
    }
}
