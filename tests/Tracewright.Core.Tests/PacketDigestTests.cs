using System.Buffers.Binary;
using Tracewright.Core.Trace;

namespace Tracewright.Core.Tests;

public class PacketDigestTests
{
    // ---------- synthetic frame + pcapng builders ----------
    private static readonly byte[] Bcast = [0xff, 0xff, 0xff, 0xff, 0xff, 0xff];
    private static readonly byte[] SsdpMac = [0x01, 0x00, 0x5e, 0x7f, 0xff, 0xfa];
    private static readonly byte[] MdnsMac = [0x01, 0x00, 0x5e, 0x00, 0x00, 0xfb];
    private static readonly byte[] PcMac = [0x52, 0x54, 0x00, 0x11, 0x22, 0x33];
    private static byte[] Mac(byte last) => [0x02, 0x00, 0x00, 0x00, 0x00, last];

    private static byte[] Udp4(byte[] dstMac, byte[] srcMac, string src, string dst, ushort dport, int vlan = -1)
    {
        var l = new List<byte>(); l.AddRange(dstMac); l.AddRange(srcMac);
        if (vlan >= 0) { l.AddRange([0x81, 0x00, (byte)(vlan >> 8), (byte)vlan]); }
        l.AddRange([0x08, 0x00]);
        var ip = new byte[20]; ip[0] = 0x45; ip[9] = 17;
        System.Net.IPAddress.Parse(src).GetAddressBytes().CopyTo(ip, 12);
        System.Net.IPAddress.Parse(dst).GetAddressBytes().CopyTo(ip, 16);
        l.AddRange(ip);
        l.AddRange([0x30, 0x39, (byte)(dport >> 8), (byte)dport, 0, 8, 0, 0]);
        return l.ToArray();
    }

    private static byte[] Arp(byte[] srcMac, string senderIp)
    {
        var l = new List<byte>(); l.AddRange(Bcast); l.AddRange(srcMac); l.AddRange([0x08, 0x06]);
        var arp = new byte[28]; arp[1] = 1; arp[2] = 8; arp[4] = 6; arp[5] = 4; arp[7] = 1;
        srcMac.CopyTo(arp, 8); System.Net.IPAddress.Parse(senderIp).GetAddressBytes().CopyTo(arp, 14);
        l.AddRange(arp); return l.ToArray();
    }

    private static byte[] Udp6(byte[] dstMac, byte[] srcMac, string src, string dst, ushort dport)
    {
        var l = new List<byte>(); l.AddRange(dstMac); l.AddRange(srcMac); l.AddRange([0x86, 0xdd]);
        var ip = new byte[40]; ip[0] = 0x60; ip[6] = 17; ip[7] = 255;
        System.Net.IPAddress.Parse(src).GetAddressBytes().CopyTo(ip, 8);
        System.Net.IPAddress.Parse(dst).GetAddressBytes().CopyTo(ip, 24);
        l.AddRange(ip); l.AddRange([0x14, 0xe9, (byte)(dport >> 8), (byte)dport, 0, 8, 0, 0]);
        return l.ToArray();
    }

    private static byte[] Pcapng(IEnumerable<byte[]> frames, bool bigEndian = false, bool simpleBlocks = false)
    {
        var ms = new MemoryStream();
        void U32(uint v) { Span<byte> b = stackalloc byte[4]; if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(b, v); else BinaryPrimitives.WriteUInt32LittleEndian(b, v); ms.Write(b); }
        void U16(ushort v) { Span<byte> b = stackalloc byte[2]; if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(b, v); else BinaryPrimitives.WriteUInt16LittleEndian(b, v); ms.Write(b); }
        void Pad(int n) { while (n++ % 4 != 0) ms.WriteByte(0); }
        // SHB
        U32(0x0A0D0D0A); U32(28); U32(0x1A2B3C4D); U16(1); U16(0); U32(0xffffffff); U32(0xffffffff); U32(28);
        // IDB, Ethernet
        U32(1); U32(20); U16(1); U16(0); U32(65535); U32(20);
        foreach (var f in frames)
        {
            var padded = (f.Length + 3) / 4 * 4;
            if (simpleBlocks) { var len = (uint)(16 + padded); U32(3); U32(len); U32((uint)f.Length); ms.Write(f); Pad(f.Length); U32(len); }
            else { var len = (uint)(32 + padded); U32(6); U32(len); U32(0); U32(0); U32(0); U32((uint)f.Length); U32((uint)f.Length); ms.Write(f); Pad(f.Length); U32(len); }
        }
        return ms.ToArray();
    }

    private static IEnumerable<byte[]> Times(int n, byte[] frame) => Enumerable.Repeat(frame, n);

    // ---------- reader ----------
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Reader_ReadsEthernetFrames_BothEndians_EnhancedAndSimpleBlocks(bool bigEndian, bool simple)
    {
        var frames = new[] { Arp(Mac(1), "192.168.1.1"), Udp4(SsdpMac, Mac(61), "192.168.1.61", "239.255.255.250", 1900) };
        var read = PcapngReader.ReadFrames(new MemoryStream(Pcapng(frames, bigEndian, simple))).ToArray();
        Assert.Equal(2, read.Length);
        Assert.Equal(frames[1], read[1].ToArray());
    }

    [Fact]
    public void Reader_TruncatedFile_StopsCleanly()
    {
        var bytes = Pcapng([Arp(Mac(1), "192.168.1.1"), Arp(Mac(2), "192.168.1.2")]);
        var read = PcapngReader.ReadFrames(new MemoryStream(bytes[..^10])).ToArray();
        Assert.Single(read);
    }

    [Fact]
    public void Reader_NotPcapng_Throws() =>
        Assert.Throws<InvalidDataException>(() => PcapngReader.ReadFrames(new MemoryStream(new byte[64])).ToArray());

    // ---------- digest ----------
    [Fact]
    public void Digest_StormSource_NamedWithProtocolShareAndRate()
    {
        var frames = Times(920, Udp4(SsdpMac, Mac(61), "192.168.1.61", "239.255.255.250", 1900))
            .Concat(Times(50, Udp4(MdnsMac, Mac(7), "192.168.1.7", "224.0.0.251", 5353)))
            .Concat(Times(30, Arp(Mac(1), "192.168.1.1")))
            .Concat(Times(500, Udp4(PcMac, Mac(1), "8.8.8.8", "192.168.1.20", 443)));
        var d = PacketDigest.FromFrames(frames.Select(f => (ReadOnlyMemory<byte>)f), windowSeconds: 10);
        Assert.Equal(1500, d.TotalFrames);
        Assert.Equal(1000, d.NonUnicastFrames);
        Assert.Equal(100, d.NonUnicastPps);
        Assert.Equal(50, d.UnicastPps);
        var top = d.Sources[0];
        Assert.Equal("192.168.1.61", top.Source);
        Assert.Equal("02:00:00:00:00:3d", top.Mac);
        Assert.Equal("SSDP", top.Protocol);
        Assert.Equal(92, top.SharePercent);
        Assert.Equal(92, top.Pps);
        Assert.Equal(["192.168.1.61", "192.168.1.7", "192.168.1.1"], d.Sources.Select(s => s.Source));
        Assert.Equal("mDNS", d.Sources[1].Protocol);
        Assert.Equal("ARP", d.Sources[2].Protocol);
    }

    [Theory]
    [InlineData(5355, "LLMNR")]
    [InlineData(137, "NetBIOS")]
    [InlineData(138, "NetBIOS")]
    [InlineData(67, "DHCP")]
    [InlineData(3702, "WS-Discovery")]
    [InlineData(10001, "Ubiquiti discovery")]
    [InlineData(9999, "UDP 9999")]
    public void Digest_ClassifiesWellKnownPorts(int port, string protocol)
    {
        var d = PacketDigest.FromFrames([Udp4(Bcast, Mac(9), "192.168.1.9", "255.255.255.255", (ushort)port)], 1);
        Assert.Equal(protocol, Assert.Single(d.Sources).Protocol);
    }

    [Fact]
    public void Digest_VlanTagged_And_IPv6Multicast()
    {
        var d = PacketDigest.FromFrames([
            Udp4(SsdpMac, Mac(5), "10.1.1.5", "239.255.255.250", 1900, vlan: 20),
            Udp6([0x33, 0x33, 0, 0, 0, 0xfb], Mac(6), "fe80::6", "ff02::fb", 5353)], 1);
        Assert.Contains(d.Sources, s => s.Source == "10.1.1.5" && s.Protocol == "SSDP");
        Assert.Contains(d.Sources, s => s.Source == "fe80::6" && s.Protocol == "mDNS");
    }

    [Fact]
    public void Digest_NonIpNonUnicast_FallsBackToMac_AndShortFramesIgnored()
    {
        var lldp = new byte[] { 0x01, 0x80, 0xc2, 0, 0, 0x0e, 2, 0, 0, 0, 0, 0x44, 0x88, 0xcc, 0, 0 };
        var d = PacketDigest.FromFrames([lldp, new byte[5]], 1);
        var s = Assert.Single(d.Sources);
        Assert.Equal("02:00:00:00:00:44", s.Source);
        Assert.Equal("EtherType 0x88CC", s.Protocol);
        Assert.Equal(1, d.TotalFrames);
    }

    [Fact]
    public void Digest_KeepsTopTen_AndMultipleProtocolsPerSource()
    {
        var frames = Enumerable.Range(1, 15).SelectMany(i => Times(i, Arp(Mac((byte)i), $"192.168.1.{i}")))
            .Concat(Times(20, Udp4(SsdpMac, Mac(15), "192.168.1.15", "239.255.255.250", 1900)));
        var d = PacketDigest.FromFrames(frames.Select(f => (ReadOnlyMemory<byte>)f), 1);
        Assert.Equal(10, d.Sources.Count);
        var top = d.Sources[0];
        Assert.Equal("192.168.1.15", top.Source);
        Assert.Equal("SSDP", top.Protocol);
        Assert.Equal(new Dictionary<string, long> { ["SSDP"] = 20, ["ARP"] = 15 }, top.Protocols);
    }

    [Fact] // found on the VM: pktmon records both directions with no direction flag; the PC's own ARP showed up as a source
    public void Digest_ExcludesFramesThisPcSent_SoRatesMatchReceivedCounters()
    {
        var frames = new[] { Arp(PcMac, "192.168.1.20"), Arp(PcMac, "192.168.1.20"), Arp(Mac(1), "192.168.1.1"), Udp4(Mac(1), PcMac, "192.168.1.20", "8.8.8.8", 443) };
        var d = PacketDigest.FromFrames(frames.Select(f => (ReadOnlyMemory<byte>)f), 1, ["52-54-00-11-22-33"]);
        Assert.Equal(1, d.TotalFrames);
        Assert.Equal(3, d.SentFramesExcluded);
        Assert.Equal("192.168.1.1", Assert.Single(d.Sources).Source);
    }

    [Fact]
    public void Digest_EmptyCapture_IsZeroNotError()
    {
        var d = PacketDigest.FromFrames([], 60);
        Assert.Equal(0, d.NonUnicastPps);
        Assert.Empty(d.Sources);
    }
}
