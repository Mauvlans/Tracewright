using System.Reflection.PortableExecutable;
using System.Text;

namespace Tracewright.Core.Collectors;

/// <summary>Import table of a PE file (driver .sys / .dll). A driver that imports fwpkclnt.sys registers WFP callouts:
/// that is how Tracewright tells a firewall/VPN/EDR network add-on from other drivers without any vendor list.
/// Reads only the headers and the import section, so large drivers (e.g. 90 MB GPU drivers) stay cheap.</summary>
public static class PeImports
{
    public static IReadOnlyList<string> Read(Stream pe)
    {
        using var reader = new PEReader(pe, PEStreamOptions.LeaveOpen);
        var h = reader.PEHeaders;
        if (h.PEHeader is null) throw new BadImageFormatException("Not a PE image (no optional header).");
        var dir = h.PEHeader.ImportTableDirectory;
        if (dir.RelativeVirtualAddress == 0) return [];

        string? Name(int rva)
        {
            var block = reader.GetSectionData(rva);
            if (block.Length == 0) return null;
            var bytes = block.GetContent(0, Math.Min(block.Length, 260));
            var end = bytes.IndexOf((byte)0);
            return end < 0 ? null : Encoding.ASCII.GetString(bytes.AsSpan()[..end]);
        }

        var names = new List<string>();
        var table = reader.GetSectionData(dir.RelativeVirtualAddress);
        if (table.Length == 0) return names;
        var desc = table.GetContent(0, Math.Min(table.Length, 20 * 512));
        for (var o = 0; o + 20 <= desc.Length; o += 20)
        {
            var span = desc.AsSpan(o, 20);
            var nameRva = BitConverter.ToInt32(span[12..16]);
            if (nameRva == 0 && BitConverter.ToInt32(span[16..20]) == 0) break;
            if (Name(nameRva) is { Length: > 0 } n) names.Add(n);
        }
        return names;
    }

    public static bool Imports(Stream pe, string module) =>
        Read(pe).Any(n => n.Equals(module, StringComparison.OrdinalIgnoreCase));
}
