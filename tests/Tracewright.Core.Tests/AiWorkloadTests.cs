using Tracewright.Core.Ai;
using Tracewright.Core.Model;
using Tracewright.Core.Rules;

namespace Tracewright.Core.Tests;

public class AiWorkloadTests
{
    private static AiCatalog Catalog => AiCatalog.Load(TestFiles.Content("ai-catalog.yaml"));
    private static ProcessFacts P(int pid, string name, string[]? modules = null, int[]? ports = null, string[]? hosts = null) =>
        new(pid, name, $@"C:\\x\\{name}.exe", modules ?? [], ports ?? [], hosts ?? []);

    [Fact]
    public void Catalog_Loads_AndRejectsUnknownKeys()
    {
        var c = Catalog;
        Assert.Contains(c.Apps, a => a.Name == "Ollama");
        Assert.Contains(c.Cloud, d => d.Domain == "api.anthropic.com");
        var bad = Path.GetTempFileName();
        File.WriteAllText(bad, "apps: []\nruntimes: []\nports: []\ncloud: []\nsurprise: 1\n");
        Assert.ThrowsAny<Exception>(() => AiCatalog.Load(bad));
    }

    [Fact]
    public void KnownApp_ByProcessName_GroupsProcesses()
    {
        var w = AiClassifier.Classify(Catalog, [P(10, "CopilotApp"), P(11, "copilotapphost"), P(12, "notepad")], selfPid: 1, cloudDetection: true);
        var copilot = Assert.Single(w);
        Assert.Equal("Microsoft Copilot", copilot.App);
        Assert.Equal(new[] { 10, 11 }, copilot.Pids);
        Assert.Contains(copilot.Evidence, e => e.Contains("process name"));
    }

    [Fact]
    public void UnknownProcess_WithAiRuntime_IsCounted_WithLibraryEvidence()
    {
        var w = Assert.Single(AiClassifier.Classify(Catalog,
            [P(20, "python", [@"C:\\venv\\Lib\\torch\\lib\\torch_cuda.dll", @"C:\\Windows\\System32\\kernel32.dll"])], 1, true));
        Assert.Equal("python", w.App);
        Assert.Equal(AiKind.RuntimeUser, w.Kind);
        Assert.Contains(w.Evidence, e => e.Contains("PyTorch (CUDA)"));
    }

    [Fact]
    public void DistinctivePort_Classifies_GenericPort_OnlySupports()
    {
        var w = AiClassifier.Classify(Catalog, [P(30, "mystery", ports: [11434]), P(31, "devserver", ports: [1234])], 1, true);
        var x = Assert.Single(w);
        Assert.Equal(30, x.Pids.Single());
        Assert.Contains(x.Evidence, e => e.Contains("11434"));
    }

    [Fact]
    public void CloudAiConnection_CountsCliAgents_AndNamesTheService()
    {
        var w = Assert.Single(AiClassifier.Classify(Catalog, [P(40, "node", hosts: ["api.anthropic.com", "registry.npmjs.org"])], 1, true));
        Assert.Equal(AiKind.CloudClient, w.Kind);
        Assert.Equal(new[] { "Anthropic API" }, w.CloudServices);
        Assert.Contains(w.Evidence, e => e.Contains("api.anthropic.com"));
    }

    [Fact]
    public void WildcardDomain_Matches_Subdomain_NotLookalike()
    {
        var w = AiClassifier.Classify(Catalog,
            [P(41, "app1", hosts: ["myres.openai.azure.com"]), P(42, "app2", hosts: ["openai.azure.com.evil.example"])], 1, true);
        Assert.Equal(41, Assert.Single(w).Pids.Single());
    }

    [Fact]
    public void CloudDetectionOff_IgnoresConnections()
    {
        Assert.Empty(AiClassifier.Classify(Catalog, [P(40, "node", hosts: ["api.anthropic.com"])], 1, cloudDetection: false));
        var known = Assert.Single(AiClassifier.Classify(Catalog, [P(10, "copilotapp", hosts: ["copilot.microsoft.com"])], 1, false));
        Assert.Empty(known.CloudServices);
    }

    [Fact]
    public void ExcludesTracewrightItself_AndSystemPids()
    {
        var w = AiClassifier.Classify(Catalog,
            [P(99, "Tracewright", ["onnxruntime.dll"]), P(4, "System", ["onnxruntime.dll"]), P(0, "Idle", ["onnxruntime.dll"])], selfPid: 99, true);
        Assert.Empty(w);
    }

    [Theory]
    [InlineData("pid_1234_luid_0x00000000_0x0000D1B5_phys_0_eng_3_engtype_3D", 1234, "0x00000000_0x0000D1B5", "3D")]
    [InlineData("pid_8_luid_0x00000000_0x00011111_phys_0_eng_0_engtype_Compute 0", 8, "0x00000000_0x00011111", "Compute 0")]
    public void GpuEngineInstance_Parses(string instance, int pid, string luid, string type)
    {
        var x = GpuInstances.ParseEngine(instance);
        Assert.Equal((pid, luid, type), (x!.Value.Pid, x.Value.Luid, x.Value.EngineType));
    }

    [Fact]
    public void GpuEngineInstance_Garbage_Null() => Assert.Null(GpuInstances.ParseEngine("_Total"));

    [Fact]
    public void Accelerator_PerProcess_SumWithinEngineType_MaxAcrossTypes()
    {
        CounterSeries S(string inst, double avg) => new(GpuInstances.EngineCounter, inst, avg, avg, avg, 5);
        var series = new[]
        {
            S("pid_50_luid_0x0_0xA_phys_0_eng_0_engtype_3D", 30), S("pid_50_luid_0x0_0xA_phys_0_eng_1_engtype_3D", 25),
            S("pid_50_luid_0x0_0xA_phys_0_eng_2_engtype_Compute 0", 40), S("pid_60_luid_0x0_0xA_phys_0_eng_0_engtype_3D", 5),
            new CounterSeries(GpuInstances.DedicatedMemoryCounter, "pid_50_luid_0x0_0xA_phys_0", 6e9, 6e9, 6e9, 5),
        };
        var u = GpuInstances.PerProcess(series);
        Assert.Equal(55, u[50].AcceleratorPercent);
        Assert.Equal(6e9, u[50].DedicatedBytes);
        Assert.Equal(5, u[60].AcceleratorPercent);
    }

    [Fact]
    public void NetParsers_ConnectionsAndDnsCache_MapHostsPerPid()
    {
        var tcp = """
            [{"LocalPort":50000,"RemoteAddress":"160.79.104.10","State":5,"OwningProcess":40},
             {"LocalPort":11434,"RemoteAddress":"0.0.0.0","State":2,"OwningProcess":30},
             {"LocalPort":50001,"RemoteAddress":"192.0.2.9","State":5,"OwningProcess":40}]
            """;
        var dns = """
            [{"Entry":"api.anthropic.com","Data":"160.79.104.10","Type":1},{"Entry":"x.example","Data":"y.example","Type":5}]
            """;
        var net = NetParsers.Parse(tcp, dns);
        Assert.Equal(new[] { 11434 }, net.ListeningPorts[30]);
        Assert.Equal(new[] { "api.anthropic.com" }, net.RemoteHosts[40]);
    }

    [Fact]
    public void NetParsers_NullFields_AreSkipped_NotThrown()
    {
        var net = NetParsers.Parse("""
            [{"LocalPort":null,"RemoteAddress":null,"State":null,"OwningProcess":null},{"LocalPort":11434,"State":2,"OwningProcess":7}]
            """, """
            [{"Entry":"api.openai.com","Data":null,"Type":null}]
            """);
        Assert.Equal(new[] { 11434 }, net.ListeningPorts[7]);
    }

    [Fact] // found on the VM: the DNS cache entry had expired while the agent's connection was still open
    public void NetParsers_KnownAiDomainsResolvedByUs_MatchWhenCacheExpired()
    {
        var tcp = """
            [{"LocalPort":50000,"RemoteAddress":"160.79.104.10","State":8,"OwningProcess":40}]
            """;
        var net = NetParsers.Parse(tcp, "[]", [("api.anthropic.com", "160.79.104.10")]);
        Assert.Equal(new[] { "api.anthropic.com" }, net.RemoteHosts[40]);
    }

    [Fact]
    public void Ai001_FiresOnCombinedCpu_Or_Accelerator_Contributing()
    {
        var t = RuleThresholds.Load(TestFiles.Content("rules.yaml"));
        AiWorkload W(string app, double cpu, double acc, long mem) => new(app, AiKind.ModelServer, [1], ["x"], [], cpu, mem, acc, 0);
        Evidence E(params AiWorkload[] w) => new("1", DateTimeOffset.Now, TimeSpan.FromHours(1), false, [],
            new InventorySnapshot([], [], [], [], new Dictionary<string, string>()), null,
            new AiSnapshot(w, 60, 8, 16L << 30, true, null));
        Assert.Null(new Ai001ResourceContention().Evaluate(E(W("a", 10, 10, 1L << 30)), t));
        var f = new Ai001ResourceContention().Evaluate(E(W("Ollama", 20, 85, 9L << 30), W("Copilot", 8, 0, 1L << 30)), t);
        Assert.NotNull(f);
        Assert.Equal(FindingKind.Contributing, f!.Kind);
        Assert.Contains(f.Evidence, i => i.Source.Contains("Ollama") && i.Value == 85);
        Assert.Contains(f.Evidence, i => i.Metric.Contains("CPU") && i.Value == 28);
        Assert.Null(new Ai001ResourceContention().Evaluate(E() with { Ai = null }, t)); // not collected: no claim
    }

    [Fact] // Adam's desktop listed a bare "svchost" loading onnxruntime.dll; name the hosted service instead
    public void Svchost_IsNamedByItsServices_AndSeparateHostsStaySeparate()
    {
        var onnx = new[] { @"C:\Windows\System32\svchost.exe", @"C:\Windows\System32\onnxruntime.dll" };
        var w = AiClassifier.Classify(Catalog, [
            new ProcessFacts(100, "svchost", onnx[0], onnx, [], [], ["Windows Studio Effects"]),
            new ProcessFacts(101, "svchost", onnx[0], onnx, [], [], ["Windows AI Fabric", "AI Actions"]),
            new ProcessFacts(102, "svchost", onnx[0], onnx, [], [])], 1, true);
        Assert.Equal(new[] { "svchost", "Windows service: AI Actions, Windows AI Fabric", "Windows service: Windows Studio Effects" }, w.Select(x => x.App));
        Assert.StartsWith("svchost.exe runs Windows Studio Effects", w[2].Evidence[0]);
    }
}
