using System.Text.Json;
using Tracewright.Core.Model;

namespace Tracewright.Core.Tests;

public class EvidenceTests
{
    [Fact]
    public void Evidence_RoundTripsJson()
    {
        var inventory = new InventorySnapshot(
            [new DriverInfo("nic", @"C:\drivers\nic.sys", "1.2", null, true)],
            [new MiniFilterInfo("WdFilter", "328010", 4)],
            [new LwfBinding("Ethernet", "ms_tcpip", "TCP/IP", true)],
            [new AdapterInfo("Ethernet", "Intel Ethernet", true, true, 1_000_000_000)],
            new Dictionary<string, string> { ["signer"] = "Access denied" });
        var evidence = new Evidence("1.0", DateTimeOffset.Parse("2026-11-30T12:00:00Z"),
            TimeSpan.FromMinutes(23), false,
            [new CounterSeries("Packets Received Non-Unicast/sec", "Intel Ethernet", 4812, 5100, 5300, 60)], inventory);

        var json = JsonSerializer.Serialize(evidence, TracewrightJson.Options);
        var copy = JsonSerializer.Deserialize<Evidence>(json, TracewrightJson.Options);

        Assert.NotNull(copy);
        Assert.Equivalent(evidence, copy, strict: true);
        Assert.Equal(json, JsonSerializer.Serialize(copy, TracewrightJson.Options));
        Assert.Contains("\"schemaVersion\"", json);
        Assert.Contains("\n", json);
    }

    [Fact]
    public void Get_MatchesCounterAndOptionalInstance()
    {
        var a = new CounterSeries("% DPC Time", "0,0", 18.4, 20, 21, 60);
        var b = a with { Instance = "0,1", Avg = 1.2 };
        var e = new Evidence("1.0", DateTimeOffset.UnixEpoch, TimeSpan.Zero, true, [a, b],
            new InventorySnapshot([], [], [], [], new Dictionary<string, string>()));
        Assert.Equal(a, e.Get("% DPC Time"));
        Assert.Equal(b, e.Get("% DPC Time", "0,1"));
        Assert.Null(e.Get("missing"));
        Assert.Null(e.Get("% DPC Time", "0,2"));
    }

    [Theory]
    [InlineData(FindingKind.Cause, "Cause")]
    [InlineData(FindingKind.Contributing, "Contributing")]
    [InlineData(FindingKind.RuledOut, "RuledOut")]
    public void Finding_RoundTripsStringEnum(FindingKind kind, string expected)
    {
        var finding = new Finding("NET-001", "Storm", kind, 3,
            [new EvidenceItem("Non-Unicast", 4812, 1000, "Ethernet")]);
        var json = JsonSerializer.Serialize(finding, TracewrightJson.Options);
        Assert.Contains($"\"kind\": \"{expected}\"", json);
        Assert.Equivalent(finding, JsonSerializer.Deserialize<Finding>(json, TracewrightJson.Options), strict: true);
    }
}
