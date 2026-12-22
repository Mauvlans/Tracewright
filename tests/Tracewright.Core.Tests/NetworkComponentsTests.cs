using Tracewright.Core.Collectors;
using Tracewright.Core.Model;

namespace Tracewright.Core.Tests;

public class NetworkComponentsTests
{
    private static readonly DriverInfo[] Drivers =
    [
        new("vpnflt", @"C:\Windows\System32\drivers\vpnflt.sys", "1.0", "Contoso VPN", true),
        new("netkvm", @"C:\Windows\System32\DriverStore\FileRepository\netkvm.inf_amd64\netkvm.sys", "100", "Red Hat, Inc. (WHQL)", true),
        new("tcpip", @"C:\Windows\System32\drivers\tcpip.sys", "10", "Microsoft Windows", false),
        new("edrnet", @"C:\Windows\System32\drivers\edrnet.sys", "2", "Fabrikam EDR", true),
    ];

    [Fact]
    public void Build_NamesNicDriver_BoundFilters_AndWfpAddOns()
    {
        var adapters = new[] { new AdapterInfo("Ethernet", "Red Hat VirtIO Ethernet Adapter", true, true, 1_000_000_000, "NETKVM.SYS") };
        var bindings = new[] { new LwfBinding("Ethernet", "contoso_vpnflt", "Contoso VPN filter", true), new LwfBinding("Ethernet", "old_filter", "Old", false) };
        var regs = NetworkComponents.ParseLwfRegistrationsJson("""
            [{"ComponentId":"contoso_vpnflt","Service":"vpnflt","ImagePath":"\\SystemRoot\\System32\\drivers\\vpnflt.sys","Description":"@%windir%\\System32\\drivers\\vpnflt.sys,-101"},
             {"ComponentId":"old_filter","Service":"oldf","ImagePath":"system32\\drivers\\oldf.sys","Description":"Old"}]
            """);
        var wfp = new[] { @"C:\Windows\System32\drivers\tcpip.sys", @"C:\Windows\System32\drivers\edrnet.sys" };
        var c = NetworkComponents.Build(Drivers, bindings, regs, adapters, wfp, @"C:\Windows");
        Assert.Equal(3, c.Count);
        Assert.Contains(c, x => x is { DriverFile: "netkvm.sys", Role: NetRole.NicDriver, ThirdParty: true });
        Assert.Contains(c, x => x is { DriverFile: "vpnflt.sys", Role: NetRole.NdisFilter, Name: "Contoso VPN filter", ThirdParty: true });
        Assert.Contains(c, x => x is { DriverFile: "edrnet.sys", Role: NetRole.WfpCallout, ThirdParty: true });
        Assert.DoesNotContain(c, x => x.DriverFile is "tcpip.sys" or "oldf.sys"); // Windows WFP platform; filter not bound
    }

    [Fact]
    public void Rss_ParsedAndMergedByAdapterName_NullSafe()
    {
        var rss = NetworkComponents.ParseRssJson("""
            [{"Name":"Ethernet","Enabled":false,"NumberOfReceiveQueues":1},{"Name":"Wi-Fi","Enabled":true,"NumberOfReceiveQueues":null}]
            """);
        var a = NetworkComponents.WithRss([new AdapterInfo("Ethernet", "x", true, true, 1), new AdapterInfo("USB", "y", false, true, 0)], rss);
        Assert.Equal((false, 1), (a[0].RssEnabled, a[0].RssQueues));
        Assert.Null(a[1].RssEnabled);
        Assert.True(rss["Wi-Fi"].Enabled);
        Assert.Null(rss["Wi-Fi"].Queues);
    }

    [Fact]
    public void Adapters_DriverFileName_Parsed()
    {
        var a = InventoryParsers.ParseAdaptersJson("""
            {"Name":"Ethernet","InterfaceDescription":"Intel","Status":"Up","HardwareInterface":true,"Speed":1000000000,"DriverFileName":"e1d68x64.sys"}
            """);
        Assert.Equal("e1d68x64.sys", a.Single().DriverFile);
    }
}
