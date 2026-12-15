using Tracewright.Core.Model;

namespace Tracewright.Core.Collectors;

public interface IInventoryCollector
{
    Task<InventorySnapshot> CollectAsync(CancellationToken ct);
}
