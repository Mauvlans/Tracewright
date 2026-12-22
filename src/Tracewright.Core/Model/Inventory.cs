namespace Tracewright.Core.Model;

public record InventorySnapshot(IReadOnlyList<DriverInfo> Drivers, IReadOnlyList<MiniFilterInfo> MiniFilters,
    IReadOnlyList<LwfBinding> Lwfs, IReadOnlyList<AdapterInfo> Adapters, IReadOnlyDictionary<string, string> Unavailable,
    IReadOnlyList<NetworkComponent>? Network = null);

/// <summary>What a driver does in the network path, so DPC/ISR stack modules can be named by role.</summary>
public enum NetRole { NicDriver, NdisFilter, WfpCallout }

/// <param name="DriverFile">Lower-case file name, as it appears in kernel module names (e.g. "vpnflt.sys").</param>
public record NetworkComponent(string DriverFile, NetRole Role, string Name, bool ThirdParty);

public record DriverInfo(string Name, string Path, string? Version, string? Signer, bool ThirdParty);
public record MiniFilterInfo(string Name, string Altitude, int Instances);
public record LwfBinding(string Adapter, string ComponentId, string DisplayName, bool Enabled);
public record AdapterInfo(string Name, string Description, bool Up, bool Physical, long LinkSpeedBps,
    string? DriverFile = null, bool? RssEnabled = null, int? RssQueues = null);
