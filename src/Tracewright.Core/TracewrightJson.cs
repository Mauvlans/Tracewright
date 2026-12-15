using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tracewright.Core;

public static class TracewrightJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
}
