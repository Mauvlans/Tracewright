using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Tracewright.Core.Playbooks;

public static class PlaybookLoader
{
    public static Playbook Load(string yamlPath)
    {
        var bytes = File.ReadAllBytes(yamlPath);
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var document = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithDuplicateKeyChecking()
            .Build().Deserialize<PlaybookDocument>(reader);
        if (document is null || string.IsNullOrWhiteSpace(document.Id) ||
            string.IsNullOrWhiteSpace(document.Title) || document.Durations is not { Count: > 0 } ||
            document.Counters is null || document.Rules is null ||
            document.Counters.Any(c => c is null || string.IsNullOrWhiteSpace(c.Path) ||
                c.PerInstance is not ("adapter" or "cpu" or "none")) ||
            document.Rules.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Playbook requires id, title, durations, counters and rules with valid values.");

        return new Playbook(document.Id, document.Title,
            document.Durations.ToDictionary(d => d.Key, d => ParseDuration(d.Value)),
            document.Counters.Select(c => new CounterSpec(c.Path!, c.PerInstance!)).ToArray(),
            document.Rules.ToArray(), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), document.Summary ?? "",
            document.Packets ?? true);
    }

    public static IReadOnlyList<Playbook> LoadAll(string dir) => Directory.EnumerateFiles(dir)
        .Where(p => Path.GetExtension(p) is ".yaml" or ".yml")
        .OrderBy(p => p, StringComparer.Ordinal).Select(Load).ToArray();

    private static TimeSpan ParseDuration(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.EndsWith('s') ||
            !double.TryParse(value[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds <= 0 || seconds >= TimeSpan.MaxValue.TotalSeconds)
            throw new InvalidDataException($"Invalid duration '{value}'; use positive seconds, e.g. 60s.");
        return TimeSpan.FromSeconds(seconds);
    }

    private sealed class PlaybookDocument
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Summary { get; set; }
        public Dictionary<string, string>? Durations { get; set; }
        public List<CounterDocument>? Counters { get; set; }
        public List<string>? Rules { get; set; }
        public bool? Packets { get; set; }
    }

    private sealed class CounterDocument
    {
        public string? Path { get; set; }
        public string? PerInstance { get; set; }
    }
}
