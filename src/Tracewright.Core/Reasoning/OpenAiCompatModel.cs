using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tracewright.Core.Reasoning;

/// <summary>Chat completions against a local llama-server (or any OpenAI-compatible endpoint). Output is constrained to
/// the narration JSON schema by the server's grammar, so the model cannot emit anything but {findingIds, narrative}.</summary>
public sealed class OpenAiCompatModel(HttpClient http, Uri endpoint, string id, JsonObject? extraRequestFields = null,
    int maxTokens = 400, double temperature = 0.2) : INarrationModel
{
    public string Id => id;

    public async Task<string> CompleteJsonAsync(string system, string user, JsonObject schema, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user }),
            ["temperature"] = temperature,
            ["max_tokens"] = maxTokens,
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "narration", ["schema"] = schema.DeepClone() },
            },
        };
        if (extraRequestFields is not null)
            foreach (var kv in extraRequestFields) body[kv.Key] = kv.Value?.DeepClone();
        using var resp = await http.PostAsJsonAsync(new Uri(endpoint, "v1/chat/completions"), body, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"model server {(int)resp.StatusCode}: {text[..Math.Min(200, text.Length)]}");
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
    }
}
