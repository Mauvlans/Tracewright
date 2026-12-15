using System.Text.Json;

namespace Tracewright.Core;

/// <summary>Null-safe numeric reads for PowerShell ConvertTo-Json output, where any property can be null
/// (disconnected adapters, closed sockets). JsonElement.TryGetInt64 throws on non-number kinds.</summary>
public static class JsonNum
{
    public static long? Long(JsonElement o, string prop) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    public static int? Int(JsonElement o, string prop) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
}
