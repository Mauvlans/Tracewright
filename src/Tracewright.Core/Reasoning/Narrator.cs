using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tracewright.Core.Presentation;
using Tracewright.Core.Report;

namespace Tracewright.Core.Reasoning;

/// <summary>A local model behind an OpenAI-compatible chat endpoint (llama-server). Returns the raw JSON text.</summary>
public interface INarrationModel
{
    string Id { get; }
    Task<string> CompleteJsonAsync(string system, string user, JsonObject schema, CancellationToken ct);
}

public enum NarrationSource { Model, ModelAfterRetry, Template }

public record NarrationResult(string Narrative, NarrationSource Source, string? ModelId, int Attempts,
    IReadOnlyList<string> Rejections, TimeSpan Elapsed);

/// <summary>Spec §5.7: the model only narrates the rules' verdict. Its output is checked by <see cref="NarrationGuard"/>,
/// retried once with the problems listed, then replaced by a template. No model = template, never an error.</summary>
public sealed class Narrator(INarrationModel? model, string systemPrompt)
{
    public static readonly JsonObject Schema = JsonNode.Parse("""
        {"type":"object","additionalProperties":false,"required":["findingIds","narrative"],
         "properties":{"findingIds":{"type":"array","items":{"type":"string"}},"narrative":{"type":"string"}}}
        """)!.AsObject();

    public async Task<NarrationResult> NarrateAsync(ReportDocument report, CancellationToken ct)
    {
        var facts = NarrationFacts.From(report);
        var clock = Stopwatch.StartNew();
        if (model is null) return new(Template(facts), NarrationSource.Template, null, 0, [], clock.Elapsed);

        var user = "Facts (JSON):\n" + JsonSerializer.Serialize(facts, TracewrightJson.Options);
        var rejections = new List<string>();
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var prompt = attempt == 1 ? user
                : user + "\n\nYour previous answer was rejected because it " + string.Join("; it ", rejections.TakeLast(5)) +
                  ". Write it again using only the facts.";
            try
            {
                var raw = await model.CompleteJsonAsync(systemPrompt, prompt, Schema, ct);
                var (ids, text) = Parse(raw);
                var problems = NarrationGuard.Check(text, ids, facts);
                if (problems.Count == 0)
                    return new(text.Trim(), attempt == 1 ? NarrationSource.Model : NarrationSource.ModelAfterRetry, model.Id, attempt, rejections, clock.Elapsed);
                rejections.AddRange(problems);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { rejections.Add("failed: " + ex.Message); }
        }
        return new(Template(facts), NarrationSource.Template, model.Id, 2, rejections, clock.Elapsed);
    }

    internal static (IReadOnlyList<string> Ids, string Text) Parse(string raw)
    {
        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start < 0 || end <= start) throw new FormatException("no JSON object in the reply");
        using var doc = JsonDocument.Parse(raw[start..(end + 1)]);
        var ids = doc.RootElement.TryGetProperty("findingIds", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : [];
        var text = doc.RootElement.TryGetProperty("narrative", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
        return (ids, text);
    }

    /// <summary>The deterministic narration: verdict plus each finding's plain headline. Used without a model and as the
    /// guardrail's fallback.</summary>
    public static string Template(NarrationFacts f)
    {
        var parts = new List<string> { f.Verdict.TrimEnd('.') + "." };
        if (f.Findings.Count == 0) parts.Add(f.VerdictDetail);
        // Inconclusive: say why, in the gap's own words (W365 field run: "found no problem" on an idle session).
        if (f.Verdict == "Inconclusive" && f.Gaps is { Count: > 0 } g)
            parts.Add("What was missing: " + string.Join("; ", g.Select(x => x.TrimEnd('.'))) + ".");
        foreach (var x in f.Findings.OrderBy(x => x.Kind == "Cause" ? 0 : 1))
            parts.Add((x.Kind == "Cause" ? "Main cause: " : "Also contributing: ") + x.Plain.TrimEnd('.') + ".");
        if (f.PreGate) parts.Add($"The PC had only been up {f.UptimeMinutes:0} minutes, so run again after {f.GateMinutes:0} minutes to confirm.");
        return string.Join(" ", parts);
    }
}
