using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Tracewright.Core.Collectors;
using Tracewright.Core.Model;

namespace Tracewright.Windows;

public sealed class WindowsInventoryCollector : IInventoryCollector
{
    public async Task<InventorySnapshot> CollectAsync(CancellationToken ct)
    {
        var unavailable = new Dictionary<string, string>();
        async Task<IReadOnlyList<T>> Section<T>(string name, Func<Task<IReadOnlyList<T>>> f)
        {
            try { return await f(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { unavailable[name] = ex.Message; return []; }
        }

        var filters = await Section("minifilters", async () =>
            InventoryParsers.ParseFltmc(await ProcessRunner.RunAsync(SystemTools.Fltmc, "filters", ct)));
        var lwfs = await Section("ndis", async () => InventoryParsers.ParseBindingsJson(await ProcessRunner.PowerShellAsync(
            "Get-NetAdapterBinding | Select-Object Name,DisplayName,ComponentID,Enabled | ConvertTo-Json -Compress", ct)));
        var adapters = await Section("adapters", async () => InventoryParsers.ParseAdaptersJson(await ProcessRunner.PowerShellAsync(
            "Get-NetAdapter | Select-Object Name,InterfaceDescription,@{n='Status';e={[string]$_.Status}},HardwareInterface,Speed,DriverFileName | ConvertTo-Json -Compress", ct)));
        try
        {
            adapters = NetworkComponents.WithRss(adapters, NetworkComponents.ParseRssJson(await ProcessRunner.PowerShellAsync(
                "Get-NetAdapterRss -ErrorAction SilentlyContinue | Select-Object Name,Enabled,NumberOfReceiveQueues | ConvertTo-Json -Compress", ct)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { unavailable["rss"] = ex.Message; }
        var drivers = await Section<DriverInfo>("drivers", async () =>
        {
            var json = await ProcessRunner.PowerShellAsync(
                "Get-CimInstance Win32_SystemDriver | Select-Object Name,DisplayName,State,PathName | ConvertTo-Json -Compress", ct);
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return InventoryParsers.ParseSystemDriversJson(json, windowsDir).Select(Describe).ToArray();
        });
        IReadOnlyList<NetworkComponent>? network = null;
        try
        {
            var regs = NetworkComponents.ParseLwfRegistrationsJson(await ProcessRunner.PowerShellAsync(LwfRegistryScript, ct));
            var wfp = drivers.Where(d => ImportsWfp(d.Path)).Select(d => d.Path).ToArray();
            network = NetworkComponents.Build(drivers, lwfs, regs, adapters, wfp, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { unavailable["network roles"] = ex.Message; }
        return new InventorySnapshot(drivers, filters, lwfs, adapters, unavailable, network);
    }

    // Network class: each NDIS filter's ComponentId → its service → the driver file (ImagePath).
    private const string LwfRegistryScript =
        "$c='HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Network\\{4d36e974-e325-11ce-bfc1-08002be10318}'; " +
        "Get-ChildItem $c -ErrorAction SilentlyContinue | ForEach-Object { $k=Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue; " +
        "$svc=(Get-ItemProperty (Join-Path $_.PSPath 'Ndi') -ErrorAction SilentlyContinue).Service; " +
        "if ($k.ComponentId -and $svc) { $img=(Get-ItemProperty \"HKLM:\\SYSTEM\\CurrentControlSet\\Services\\$svc\" -ErrorAction SilentlyContinue).ImagePath; " +
        "if ($img) { [pscustomobject]@{ComponentId=$k.ComponentId; Service=$svc; ImagePath=[string]$img; Description=[string]$k.Description} } } } | ConvertTo-Json -Compress";

    private static bool ImportsWfp(string path)
    {
        try { using var fs = File.OpenRead(path); return PeImports.Imports(fs, "fwpkclnt.sys"); }
        catch { return false; }
    }

    private static DriverInfo Describe(DriverRow r)
    {
        var path = r.Path;
        string? version = null, company = null, signer = null;
        try { var fv = FileVersionInfo.GetVersionInfo(path); version = fv.FileVersion; company = fv.CompanyName; } catch { }
        try
        {
#pragma warning disable SYSLIB0057 // embedded Authenticode only; catalog-signed inbox drivers fall back to CompanyName
            using var raw = X509Certificate.CreateFromSignedFile(path);
            using var cert = new X509Certificate2(raw);
#pragma warning restore SYSLIB0057
            signer = cert.GetNameInfo(X509NameType.SimpleName, false);
        }
        catch { }
        var whql = signer?.Contains("Hardware Compatibility Publisher", StringComparison.OrdinalIgnoreCase) == true;
        var author = whql ? $"{company ?? "unknown vendor"} (WHQL)" : signer ?? company;
        return new DriverInfo(r.Name, path, version, author, InventoryParsers.IsThirdParty(signer, company));
    }
}
