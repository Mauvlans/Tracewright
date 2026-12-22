using System.Net;
using System.Security.Cryptography;
using Tracewright.Core.Reasoning;

namespace Tracewright.Core.Tests;

public class ModelStoreTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("tw-models-").FullName;
    public void Dispose() => Directory.Delete(dir, true);

    private sealed class Bytes(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    [Fact]
    public void Catalog_ShippedYaml_EveryEntryPinned()
    {
        var c = ModelCatalog.Load(TestFiles.Content("models.yaml"));
        Assert.NotEmpty(c.Models);
        Assert.All(c.Models, m => { Assert.StartsWith("https://", m.Url); Assert.Equal(64, m.Sha256.Length); Assert.EndsWith(".gguf", m.FileName); });
        Assert.True(c.Default == "none" || c.Models.Any(m => m.Id == c.Default));
        Assert.False(c.Get("qwen3-1.7b").Extra!["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Download_HashMatches_Installs_Mismatch_LeavesNothing()
    {
        var body = RandomNumberGenerator.GetBytes(3 << 20);
        var sha = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        using var http = new HttpClient(new Bytes(body));
        var dest = Path.Combine(dir, "m.gguf");
        await ModelStore.DownloadVerifiedAsync(http, "https://example/m.gguf", sha, dest, null, default);
        Assert.Equal(body, File.ReadAllBytes(dest));

        var bad = Path.Combine(dir, "bad.gguf");
        await Assert.ThrowsAsync<InvalidDataException>(() => ModelStore.DownloadVerifiedAsync(http, "https://example/m.gguf", new string('0', 64), bad, null, default));
        Assert.False(File.Exists(bad));
        Assert.False(File.Exists(bad + ".download"));
    }

    [Fact]
    public void Store_SelectedAndInstalledState()
    {
        var c = ModelCatalog.Load(TestFiles.Content("models.yaml"));
        var s = new ModelStore(dir);
        var m = c.Models[0];
        Assert.Null(s.Selected);
        Assert.False(s.Installed(m));
        File.WriteAllText(s.ModelPath(m), "x");
        Assert.False(s.Installed(m)); // no verified marker: a partial or tampered copy never counts
        File.WriteAllText(s.ModelPath(m) + ".verified", m.Sha256);
        Assert.True(s.Installed(m));
        s.Select(m.Id);
        Assert.Equal(m.Id, s.Selected);
        s.Select(null);
        Assert.Null(s.Selected);
    }
}
