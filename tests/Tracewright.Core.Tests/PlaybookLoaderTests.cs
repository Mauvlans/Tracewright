using System.Security.Cryptography;
using Tracewright.Core.Playbooks;

namespace Tracewright.Core.Tests;

public class PlaybookLoaderTests
{
    [Fact]
    public void Load_NetworkSlow_HasRulesAndHash()
    {
        var path = TestFiles.Content("playbooks", "network-slow.yaml");
        var p = PlaybookLoader.Load(path);
        Assert.Equal("network-slow", p.Id);
        Assert.False(string.IsNullOrWhiteSpace(p.Title));
        Assert.Equal(new[] { "NET-001", "NET-002", "NET-003", "NET-004", "CPU-001", "NET-005", "AI-001" }, p.Rules);
        Assert.Equal(TimeSpan.FromSeconds(60), p.Durations["quick"]);
        Assert.Equal(TimeSpan.FromSeconds(120), p.Durations["standard"]);
        Assert.Matches("^[0-9a-fA-F]{64}$", p.ContentHash);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(), p.ContentHash);
        Assert.Equal(new[]
        {
            @"\Network Interface(*)\Packets Received Non-Unicast/sec",
            @"\Network Interface(*)\Packets Received Unicast/sec",
            @"\Processor Information(*)\% DPC Time",
            @"\Processor Information(*)\% Interrupt Time",
            @"\TCPv4\Segments Retransmitted/sec"
        }, p.Counters.Select(c => c.Path));
        Assert.Equal(new[] { "adapter", "adapter", "cpu", "cpu", "none" }, p.Counters.Select(c => c.PerInstance));
    }

    [Theory]
    [InlineData("unexpected: true")]
    [InlineData("counters: [{path: foo, perInstance: none, unexpected: true}]")]
    public void Load_UnknownKey_Throws(string yaml)
    {
        using var file = new TempYaml(yaml);
        var error = Assert.ThrowsAny<YamlDotNet.Core.YamlException>(() => PlaybookLoader.Load(file.Path));
        Assert.Contains("unexpected", error.Message);
    }

    [Fact]
    public void LoadAll_LoadsYamlFilesInStableOrder()
    {
        using var file = new TempYaml(File.ReadAllText(TestFiles.Content("playbooks", "network-slow.yaml")));
        File.Copy(file.Path, Path.Combine(file.DirectoryPath, "a.yml"));
        File.WriteAllText(Path.Combine(file.DirectoryPath, "ignored.txt"), "not YAML");
        var all = PlaybookLoader.LoadAll(file.DirectoryPath);
        Assert.Equal(2, all.Count);
        Assert.All(all, p => Assert.Equal("network-slow", p.Id));
    }

    [Theory]
    [InlineData("id: sample")]
    [InlineData("id: sample\ntitle: Sample\ndurations: {quick: nope}\ncounters: []\nrules: []")]
    public void Load_InvalidDocument_Throws(string yaml)
    {
        using var file = new TempYaml(yaml);
        Assert.ThrowsAny<Exception>(() => PlaybookLoader.Load(file.Path));
    }
}
