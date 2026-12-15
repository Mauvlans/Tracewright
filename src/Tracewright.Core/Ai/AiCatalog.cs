using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Tracewright.Core.Ai;

public sealed class AiCatalog
{
    public List<AppEntry> Apps { get; set; } = [];
    public List<RuntimeEntry> Runtimes { get; set; } = [];
    public List<PortEntry> Ports { get; set; } = [];
    public List<CloudEntry> Cloud { get; set; } = [];

    public sealed class AppEntry { public string Name { get; set; } = ""; public string Kind { get; set; } = ""; public List<string> Processes { get; set; } = []; }
    public sealed class RuntimeEntry { public string Library { get; set; } = ""; public string Label { get; set; } = ""; }
    public sealed class PortEntry { public int Port { get; set; } public string Label { get; set; } = ""; public bool Classify { get; set; } }
    public sealed class CloudEntry { public string Domain { get; set; } = ""; public string Label { get; set; } = ""; }

    /// <summary>Strict load: unknown keys or empty names throw, so a typo can't silently disable detection.</summary>
    public static AiCatalog Load(string path)
    {
        using var reader = File.OpenText(path);
        var c = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance).WithDuplicateKeyChecking()
            .Build().Deserialize<AiCatalog>(reader) ?? throw new InvalidDataException("Empty AI catalog.");
        if (c.Apps.Any(a => a.Name.Length == 0 || a.Processes.Count == 0 || ParseKind(a.Kind) is null) ||
            c.Runtimes.Any(r => r.Library.Length == 0 || r.Label.Length == 0) ||
            c.Ports.Any(p => p.Port is <= 0 or > 65535) || c.Cloud.Any(d => d.Domain.Length == 0 || d.Label.Length == 0))
            throw new InvalidDataException("AI catalog has an entry with a missing name, kind, library, port or domain.");
        return c;
    }

    public static AiKind? ParseKind(string s) => s switch
    {
        "assistant" => AiKind.Assistant, "coding-agent" => AiKind.CodingAgent, "model-server" => AiKind.ModelServer,
        "windows-ai" => AiKind.WindowsAi, _ => null,
    };
}
