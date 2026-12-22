using System.Security.Cryptography;
using System.Text.Json.Nodes;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Tracewright.Core.Reasoning;

public sealed class RuntimeEntry
{
    public string Version { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
}

public sealed class ModelEntry
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string License { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public string? RequestFields { get; set; }
    public string FileName => Path.GetFileName(new Uri(Url).AbsolutePath);
    public JsonObject? Extra => RequestFields is { Length: > 0 } s ? JsonNode.Parse(s)!.AsObject() : null;
}

public sealed class ModelCatalog
{
    public RuntimeEntry Runtime { get; set; } = new();
    public string Default { get; set; } = "none";
    public List<ModelEntry> Models { get; set; } = [];

    public static ModelCatalog Load(string path)
    {
        var c = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance).Build()
            .Deserialize<ModelCatalog>(File.ReadAllText(path)) ?? throw new InvalidDataException("models.yaml is empty.");
        foreach (var m in c.Models)
            if (m.Id.Length == 0 || !m.Url.StartsWith("https://", StringComparison.Ordinal) || m.Sha256.Length != 64)
                throw new InvalidDataException($"models.yaml: model '{m.Id}' needs an https url and a sha256.");
        if (!c.Runtime.Url.StartsWith("https://", StringComparison.Ordinal) || c.Runtime.Sha256.Length != 64)
            throw new InvalidDataException("models.yaml: runtime needs an https url and a sha256.");
        return c;
    }

    public ModelEntry Get(string id) => Models.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown model '{id}'. Known: {string.Join(", ", Models.Select(m => m.Id))}.");
}

/// <summary>Where models live (%ProgramData%\Tracewright\models) and which one is selected. A model counts as
/// installed only if its file hash was verified at download time (marker file written after the check).</summary>
public sealed class ModelStore(string root)
{
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Tracewright", "models");
    public string Root => root;
    public string RuntimeDir(RuntimeEntry r) => Path.Combine(root, "llama.cpp-" + r.Version);
    public string ModelPath(ModelEntry m) => Path.Combine(root, m.FileName);
    private string SelectedFile => Path.Combine(root, "selected.txt");

    public bool RuntimeInstalled(RuntimeEntry r) => File.Exists(Path.Combine(RuntimeDir(r), ".verified"));
    public bool Installed(ModelEntry m) => File.Exists(ModelPath(m)) && File.Exists(ModelPath(m) + ".verified");

    public string? Selected => File.Exists(SelectedFile) ? File.ReadAllText(SelectedFile).Trim() is { Length: > 0 } s ? s : null : null;
    public void Select(string? id)
    {
        Directory.CreateDirectory(root);
        if (id is null) File.Delete(SelectedFile); else File.WriteAllText(SelectedFile, id);
    }

    /// <summary>Download to a temp file while hashing; only a matching hash is moved into place.</summary>
    public static async Task DownloadVerifiedAsync(HttpClient http, string url, string sha256, string dest, IProgress<(long Done, long? Total)>? progress, CancellationToken ct)
    {
        var tmp = dest + ".download";
        using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[1 << 20];
            long done = 0, lastReport = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                hash.AppendData(buf, 0, n);
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (done - lastReport > 32 << 20) { progress?.Report((done, total)); lastReport = done; }
            }
            progress?.Report((done, total));
            var got = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (got != sha256.ToLowerInvariant())
            {
                dst.Close();
                File.Delete(tmp);
                throw new InvalidDataException($"Download of {Path.GetFileName(dest)} failed verification (sha256 {got}, expected {sha256}). Nothing was installed.");
            }
        }
        File.Move(tmp, dest, overwrite: true);
    }
}
