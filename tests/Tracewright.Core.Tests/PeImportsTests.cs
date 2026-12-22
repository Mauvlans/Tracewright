using Tracewright.Core.Collectors;

namespace Tracewright.Core.Tests;

public class PeImportsTests
{
    /// <summary>Minimal PE32+ image: one section holding an import directory for the given DLL names.</summary>
    private static byte[] Pe(params string[] imports)
    {
        const int secRva = 0x1000, secRaw = 0x200;
        var sec = new List<byte>();
        var descSize = (imports.Length + 1) * 20;
        var namesStart = descSize;
        var nameOffsets = new List<int>();
        var namesBlob = new List<byte>();
        foreach (var n in imports) { nameOffsets.Add(namesStart + namesBlob.Count); namesBlob.AddRange(System.Text.Encoding.ASCII.GetBytes(n)); namesBlob.Add(0); }
        foreach (var off in nameOffsets)
        {
            var d = new byte[20];
            BitConverter.GetBytes(secRva + off).CopyTo(d, 12);  // Name RVA
            BitConverter.GetBytes(secRva + 0x800).CopyTo(d, 16); // FirstThunk (non-zero)
            sec.AddRange(d);
        }
        sec.AddRange(new byte[20]);
        sec.AddRange(namesBlob);
        while (sec.Count % 0x200 != 0) sec.Add(0);

        var img = new byte[secRaw + sec.Count];
        img[0] = (byte)'M'; img[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(img, 0x3c);
        var pe = 0x80;
        img[pe] = (byte)'P'; img[pe + 1] = (byte)'E';
        BitConverter.GetBytes((ushort)0x8664).CopyTo(img, pe + 4);   // machine
        BitConverter.GetBytes((ushort)1).CopyTo(img, pe + 6);        // sections
        BitConverter.GetBytes((ushort)240).CopyTo(img, pe + 20);     // optional header size (PE32+)
        BitConverter.GetBytes((ushort)0x2022).CopyTo(img, pe + 22);  // characteristics
        var opt = pe + 24;
        BitConverter.GetBytes((ushort)0x20b).CopyTo(img, opt);       // PE32+
        BitConverter.GetBytes(0x1000).CopyTo(img, opt + 32);         // section alignment
        BitConverter.GetBytes(0x200).CopyTo(img, opt + 36);          // file alignment
        BitConverter.GetBytes((ushort)6).CopyTo(img, opt + 40);      // OS major
        BitConverter.GetBytes((ushort)6).CopyTo(img, opt + 48);      // subsystem major
        BitConverter.GetBytes(0x1000 + ((sec.Count + 0xfff) & ~0xfff)).CopyTo(img, opt + 56); // size of image
        BitConverter.GetBytes(0x200).CopyTo(img, opt + 60);          // size of headers
        BitConverter.GetBytes((ushort)1).CopyTo(img, opt + 68);      // subsystem native
        BitConverter.GetBytes(16).CopyTo(img, opt + 108);            // number of data directories
        BitConverter.GetBytes(secRva).CopyTo(img, opt + 112 + 8);    // import directory RVA
        BitConverter.GetBytes(descSize).CopyTo(img, opt + 112 + 12);
        var sh = opt + 240;
        System.Text.Encoding.ASCII.GetBytes(".idata\0\0").CopyTo(img, sh);
        BitConverter.GetBytes(sec.Count).CopyTo(img, sh + 8);        // virtual size
        BitConverter.GetBytes(secRva).CopyTo(img, sh + 12);
        BitConverter.GetBytes(sec.Count).CopyTo(img, sh + 16);       // raw size
        BitConverter.GetBytes(secRaw).CopyTo(img, sh + 20);
        BitConverter.GetBytes(0x40000040).CopyTo(img, sh + 36);
        sec.ToArray().CopyTo(img, secRaw);
        return img;
    }

    [Fact]
    public void Reads_ImportNames_AndDetectsWfpCalloutDriver()
    {
        var vpn = Pe("ntoskrnl.exe", "NDIS.SYS", "fwpkclnt.sys");
        Assert.Equal(new[] { "ntoskrnl.exe", "NDIS.SYS", "fwpkclnt.sys" }, PeImports.Read(new MemoryStream(vpn)));
        Assert.True(PeImports.Imports(new MemoryStream(vpn), "FWPKCLNT.SYS"));
        Assert.False(PeImports.Imports(new MemoryStream(Pe("ntoskrnl.exe", "HAL.dll")), "fwpkclnt.sys"));
    }

    [Fact]
    public void RealWindowsBinary_FromTheTraceEventPackage()
    {
        var path = Path.Combine(Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages"),
            "microsoft.diagnostics.tracing.traceevent", "3.2.8", "build", "native", "amd64", "KernelTraceControl.dll");
        if (!File.Exists(path)) return; // package cache not present on this machine
        using var fs = File.OpenRead(path);
        var names = PeImports.Read(fs);
        Assert.Contains("ntdll.dll", names);
        Assert.Contains("OLEAUT32.dll", names);
    }

    [Fact]
    public void NotAPe_Throws() => Assert.ThrowsAny<Exception>(() => PeImports.Read(new MemoryStream(new byte[64])));
}
