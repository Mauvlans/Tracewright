namespace Tracewright.Core.Model;

public record InventorySnapshot(IReadOnlyList<DriverInfo> Drivers, IReadOnlyList<MiniFilterInfo> MiniFilters,
    IReadOnlyList<LwfBinding> Lwfs, IReadOnlyList<AdapterInfo> Adapters, IReadOnlyDictionary<string, string> Unavailable);

public record DriverInfo(string Name, string Path, string? Version, string? Signer, bool ThirdParty);
public record MiniFilterInfo(string Name, string Altitude, int Instances);
public record LwfBinding(string Adapter, string ComponentId, string DisplayName, bool Enabled);
public record AdapterInfo(string Name, string Description, bool Up, bool Physical, long LinkSpeedBps);
