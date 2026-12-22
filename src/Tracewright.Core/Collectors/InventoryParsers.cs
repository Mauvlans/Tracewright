using System.Text.Json;
using Tracewright.Core.Model;

namespace Tracewright.Core.Collectors;

public record DriverRow(string Name, string DisplayName, string Path);

/// <summary>Pure parsers for the text/JSON emitted by in-box Windows tools, testable off-Windows.</summary>
public static class InventoryParsers
{
    // Protocols and clients bound to adapters; everything else in Get-NetAdapterBinding is a filter (LWF) or service.
    private static readonly HashSet<string> NonFilterComponents = new(StringComparer.OrdinalIgnoreCase)
    {
        "ms_tcpip", "ms_tcpip6", "ms_msclient", "ms_server", "ms_lltdio", "ms_rspndr", "ms_lldp", "ms_implat",
    };

    public static IReadOnlyList<MiniFilterInfo> ParseFltmc(string text)
    {
        var result = new List<MiniFilterInfo>();
        var inTable = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("---", StringComparison.Ordinal)) { inTable = true; continue; }
            if (!inTable || string.IsNullOrWhiteSpace(line)) continue;
            var t = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // Name  Instances  Altitude  Frame ; legacy filters print "<Legacy>" in place of the frame.
            if (t.Length < 3 || !int.TryParse(t[1], out var instances)) continue;
            result.Add(new MiniFilterInfo(t[0], t[2], instances));
        }
        return result;
    }

    public static IReadOnlyList<LwfBinding> ParseBindingsJson(string json) =>
        ParseObjects(json)
            .Select(o => new LwfBinding(Str(o, "Name"), Str(o, "ComponentID"), Str(o, "DisplayName"),
                o.TryGetProperty("Enabled", out var e) && e.ValueKind == JsonValueKind.True))
            .Where(b => !NonFilterComponents.Contains(b.ComponentId))
            .ToArray();

    public static IReadOnlyList<AdapterInfo> ParseAdaptersJson(string json) =>
        ParseObjects(json)
            .Select(o => new AdapterInfo(Str(o, "Name"), Str(o, "InterfaceDescription"),
                string.Equals(Str(o, "Status"), "Up", StringComparison.OrdinalIgnoreCase),
                o.TryGetProperty("HardwareInterface", out var h) && h.ValueKind == JsonValueKind.True,
                JsonNum.Long(o, "Speed") ?? 0, Str(o, "DriverFileName") is { Length: > 0 } f ? f.ToLowerInvariant() : null))
            .ToArray();

    /// <summary>Parses <c>Get-CimInstance Win32_SystemDriver | Select Name,DisplayName,State,PathName | ConvertTo-Json</c>.
    /// Replaces driverquery, whose headers, state values and code page are localized. Throws on unexpected shape so the
    /// section is reported unavailable rather than silently empty.</summary>
    public static IReadOnlyList<DriverRow> ParseSystemDriversJson(string json, string windowsDir)
    {
        var rows = ParseObjects(json).ToArray();
        if (rows.Length > 0 && !rows[0].TryGetProperty("State", out _))
            throw new InvalidDataException("Win32_SystemDriver output has no State property.");
        return rows.Where(o => Str(o, "State").Equals("Running", StringComparison.OrdinalIgnoreCase))
            .Select(o => new DriverRow(Str(o, "Name"), Str(o, "DisplayName"), NormalizeDriverPath(Str(o, "PathName"), windowsDir)))
            .ToArray();
    }

    /// <summary>Service ImagePath forms: <c>\SystemRoot\...</c>, <c>%SystemRoot%\...</c>, relative <c>system32\...</c>,
    /// NT <c>\??\C:\...</c>, quoted, or absolute.</summary>
    public static string NormalizeDriverPath(string raw, string windowsDir)
    {
        var p = raw.Trim().Trim('"');
        if (p.Length == 0) return "";
        if (p.StartsWith(@"\??\", StringComparison.Ordinal)) return p[4..];
        if (p.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) return windowsDir + p[11..];
        if (p.StartsWith("%SystemRoot%", StringComparison.OrdinalIgnoreCase)) return windowsDir + p[12..];
        if (p.Length > 1 && p[1] == ':') return p;
        return windowsDir.TrimEnd('\\') + "\\" + p.TrimStart('\\');
    }

    /// <summary>Third-party = the driver's author is not Microsoft. WHQL-attested vendor drivers are signed by
    /// "Microsoft Windows Hardware Compatibility Publisher", so for those (and unsigned/catalog-signed files) the
    /// file's CompanyName decides; a WHQL signature with no company is a vendor driver.</summary>
    public static bool IsThirdParty(string? signer, string? company)
    {
        var whql = signer?.Contains("Hardware Compatibility Publisher", StringComparison.OrdinalIgnoreCase) == true;
        if (!string.IsNullOrWhiteSpace(signer) && !whql) return !signer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(company)) return !company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private static IEnumerable<JsonElement> ParseObjects(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var doc = JsonDocument.Parse(json);
        // ConvertTo-Json emits a bare object (not an array) when there is exactly one item.
        var root = doc.RootElement.Clone();
        return root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() :
            root.ValueKind == JsonValueKind.Object ? [root] : [];
    }

    private static string Str(JsonElement o, string prop) =>
        o.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}
