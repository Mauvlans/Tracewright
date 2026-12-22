using System.IO.Compression;
using System.Text.Json;
using Tracewright.Core.Report;

namespace Tracewright.Core.Tests;

public class RunExportTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("tw-export-").FullName;
    public void Dispose() => Directory.Delete(dir, true);

    private string Run()
    {
        var run = Directory.CreateDirectory(Path.Combine(dir, "r-20261222-085902")).FullName;
        File.WriteAllText(Path.Combine(run, "report.json"), """
            {"findings":[{"ruleId":"NET-001","subject":"192.168.1.20","title":"Non-unicast storm on Ethernet from 192.168.1.20 (SSDP)"}],
             "trace":{"packets":{"sources":[{"source":"192.168.1.20","mac":"AC:8B:A9:6F:22:5B","protocol":"SSDP"},
                                             {"source":"fe80::ae8b:a9ff:fe6f:225b","mac":"ac-8b-a9-6f-22-5b","protocol":"ICMPv6"},
                                             {"source":"169.254.99.1","mac":"02:00:00:00:00:01","protocol":"SSDP"}]}},
             "narration":{"narrative":"A device at 192.168.1.20 sends to 239.255.255.250 and ff02::c.","elapsed":"00:00:08.6972356"},
             "machine":{"uptime":"3.23:46:05.6560000"}}
            """);
        File.WriteAllText(Path.Combine(run, "inventory.json"), """
            {"drivers":[{"name":"rt25cx21x64.sys","version":"10.0.1.42"}],"adapters":[{"name":"Ethernet","dns":"8.8.8.8"}]}
            """);
        File.WriteAllText(Path.Combine(run, "trace.etl"), "binary");
        return run;
    }

    private static Dictionary<string, string> Read(string zip)
    {
        using var z = ZipFile.OpenRead(zip);
        return z.Entries.ToDictionary(e => e.FullName, e => new StreamReader(e.Open()).ReadToEnd());
    }

    [Fact]
    public void Redacted_ConsistentPseudonyms_KeepsKindsVendorVersionsAndGroups_NoTraces()
    {
        var zip = Path.Combine(dir, "out.zip");
        var res = RunExport.Create(Run(), zip);
        var f = Read(zip);
        Assert.Equal(["report.json", "inventory.json", "README.txt"], f.Keys.ToArray());
        var all = string.Join("\n", f.Values);
        foreach (var leaked in new[] { "192.168.1.20", "fe80::", "169.254.99.1", "8.8.8.8", "6f:22:5b", "6F:22:5B", "00:00:01" })
            Assert.DoesNotContain(leaked, all, StringComparison.OrdinalIgnoreCase);

        var rep = JsonDocument.Parse(f["report.json"]).RootElement;
        var src = rep.GetProperty("trace").GetProperty("packets").GetProperty("sources");
        var ip = src[0].GetProperty("source").GetString()!;
        Assert.StartsWith("private-ip-", ip);
        Assert.Equal(ip, rep.GetProperty("findings")[0].GetProperty("subject").GetString());           // same name in every place
        Assert.Contains($"from {ip} (SSDP)", rep.GetProperty("findings")[0].GetProperty("title").GetString());
        Assert.StartsWith("ipv6-", src[1].GetProperty("source").GetString());
        Assert.StartsWith("link-local-ip-", src[2].GetProperty("source").GetString());
        Assert.StartsWith("ac:8b:a9:xx:xx:", src[0].GetProperty("mac").GetString());                      // vendor kept
        Assert.Equal(src[0].GetProperty("mac").GetString(), src[1].GetProperty("mac").GetString());     // ':' and '-' forms are one MAC
        var narrative = rep.GetProperty("narration").GetProperty("narrative").GetString()!;
        Assert.Contains("239.255.255.250", narrative);                                                  // protocol group addresses kept
        Assert.Contains("ff02::c", narrative);
        Assert.Equal("00:00:08.6972356", rep.GetProperty("narration").GetProperty("elapsed").GetString()); // not mistaken for IPv6
        Assert.Equal("3.23:46:05.6560000", rep.GetProperty("machine").GetProperty("uptime").GetString());
        var inv = JsonDocument.Parse(f["inventory.json"]).RootElement;
        Assert.Equal("10.0.1.42", inv.GetProperty("drivers")[0].GetProperty("version").GetString());    // versions look like IPs
        Assert.StartsWith("public-ip-", inv.GetProperty("adapters")[0].GetProperty("dns").GetString());
        Assert.Equal(4, res.AddressesRedacted);
        Assert.Equal(2, res.MacsRedacted);
    }

    [Fact]
    public void NotRedacted_IsMarkedInReadme()
    {
        var zip = Path.Combine(dir, "raw.zip");
        RunExport.Create(Run(), zip, redact: false);
        var f = Read(zip);
        Assert.Contains("192.168.1.20", f["report.json"]);
        Assert.Contains("NOT redacted", f["README.txt"]);
    }
}
