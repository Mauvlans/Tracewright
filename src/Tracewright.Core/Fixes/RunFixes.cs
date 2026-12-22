using System.Text.Json;
using Tracewright.Core.Model;

namespace Tracewright.Core.Fixes;

/// <summary>Everything the Fix & verify screen / `tw fix` needs from a finished run folder.</summary>
public record RunFixes(string RunDir, string RunId, string Symptom, string Depth, Evidence Evidence, IReadOnlyList<Finding> Findings,
    IReadOnlyList<FixProposal> Proposals, IReadOnlyList<FixJournalEntry> Journal)
{
    public static RunFixes Load(string runDir)
    {
        if (!Directory.Exists(runDir)) throw new DirectoryNotFoundException($"Run folder not found: {runDir}");
        T Read<T>(string f) => JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(runDir, f)), TracewrightJson.Options)
            ?? throw new InvalidDataException($"{f} is empty.");
        var evidence = Read<Evidence>("evidence.json");
        var findings = Read<List<Finding>>("findings.json");
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(runDir, "report.json")));
        string S(string p) => report.RootElement.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        return new RunFixes(runDir, Path.GetFileName(runDir), S("symptom"), S("depth"), evidence, findings,
            FixCatalog.Propose(evidence, findings), FixEngine.ReadJournal(runDir));
    }

    public FixProposal Find(string fixId) => Proposals.FirstOrDefault(p => p.FixId.Equals(fixId, StringComparison.OrdinalIgnoreCase))
        ?? throw new FixException($"'{fixId}' is not a fix proposed by run {RunId}. Proposed: {string.Join(", ", Proposals.Select(p => p.FixId))}.");

    /// <summary>When the newest still-applied fix went in (the Verifier's 15-minute clock).</summary>
    public DateTimeOffset? LastAppliedAt => Journal.Where(j => j.Status == FixStatus.Applied).Select(j => (DateTimeOffset?)j.At).Max();
}
