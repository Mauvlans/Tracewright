using Tracewright.Core.Collectors;

namespace Tracewright.Core.Tests;

public class ParsersTests
{
    private static string Raw(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "raw", name));

    [Fact]
    public void ParseFltmc_Sample_ReturnsWdFilterAltitude328010()
    {
        var filters = InventoryParsers.ParseFltmc(Raw("fltmc-filters.txt"));
        Assert.Equal(10, filters.Count);
        var wd = Assert.Single(filters, f => f.Name == "WdFilter");
        Assert.Equal("328010", wd.Altitude);
        Assert.Equal(10, wd.Instances);
        Assert.Equal("385250.5", filters.Single(f => f.Name == "UCPD").Altitude);
    }

    [Fact]
    public void ParseFltmc_Garbage_ReturnsEmpty() => Assert.Empty(InventoryParsers.ParseFltmc("Access is denied.\r\n"));

    [Fact]
    public void ParseBindings_SingleObjectJson_NotArray_Works()
    {
        var b = Assert.Single(InventoryParsers.ParseBindingsJson(Raw("netadapterbinding-single.json")));
        Assert.Equal(("Ethernet", "INSECURE_NPCAP", true), (b.Adapter, b.ComponentId, b.Enabled));
    }

    [Fact]
    public void ParseBindings_ExcludesProtocolsAndClients()
    {
        var ids = InventoryParsers.ParseBindingsJson(Raw("netadapterbinding.json")).Select(b => b.ComponentId).ToArray();
        Assert.Equal(new[] { "ms_pacer", "INSECURE_NPCAP" }, ids);
    }

    [Fact]
    public void ParseBindings_EmptyOutput_ReturnsEmpty() => Assert.Empty(InventoryParsers.ParseBindingsJson("  "));

    [Fact]
    public void ParseAdapters_FlagsVirtualAsNonPhysical()
    {
        var a = InventoryParsers.ParseAdaptersJson(Raw("netadapter.json"));
        Assert.Equal(3, a.Count);
        Assert.True(a[0].Physical && a[0].Up);
        Assert.Equal(1_000_000_000, a[0].LinkSpeedBps);
        Assert.False(a[1].Physical);
        Assert.False(a[2].Up);
    }

    [Theory]
    [InlineData("Microsoft Windows", false)]
    [InlineData("Microsoft Windows Hardware Compatibility Publisher", true)] // WHQL: Microsoft signs vendor drivers
    [InlineData("Insecure.Com LLC", true)]
    [InlineData(null, true)]
    public void IsThirdParty_BySignerOrCompany(string? signerOrCompany, bool expected) =>
        Assert.Equal(expected, InventoryParsers.IsThirdParty(signerOrCompany, null));

    [Theory] // measured on TW-M1-Test: netkvm/vioscsi/balloon are WHCP-signed Red Hat drivers
    [InlineData("Red Hat, Inc.", true)]
    [InlineData("Microsoft Corporation", false)]
    public void IsThirdParty_WhqlSigner_DecidesByCompany(string company, bool expected) =>
        Assert.Equal(expected, InventoryParsers.IsThirdParty("Microsoft Windows Hardware Compatibility Publisher", company));

    [Fact]
    public void IsThirdParty_NoSigner_FallsBackToCompany() =>
        Assert.False(InventoryParsers.IsThirdParty(null, "Microsoft Corporation"));

    [Fact] // Adam's PC, run r-20261214-172109: a disconnected/virtual adapter reports "Speed": null → whole section was lost
    public void Adapters_NullOrStringSpeed_DoesNotThrow()
    {
        var a = InventoryParsers.ParseAdaptersJson("""
            [{"Name":"Ethernet","InterfaceDescription":"Intel","Status":"Up","HardwareInterface":true,"Speed":1000000000},
             {"Name":"Wi-Fi","InterfaceDescription":"Intel Wi-Fi","Status":"Disconnected","HardwareInterface":true,"Speed":null},
             {"Name":"VPN","InterfaceDescription":"Tunnel","Status":"Up","HardwareInterface":false,"Speed":"9999"}]
            """);
        Assert.Equal(3, a.Count);
        Assert.Equal(1000000000, a[0].LinkSpeedBps);
        Assert.Equal(0, a[1].LinkSpeedBps);
        Assert.Equal(0, a[2].LinkSpeedBps);
    }
}
