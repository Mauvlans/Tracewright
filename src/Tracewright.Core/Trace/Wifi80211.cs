namespace Tracewright.Core.Trace;

/// <summary>802.11 data frame → Ethernet II frame (DA, SA, EtherType, payload), so Wi-Fi captures get the same
/// broadcast/multicast and sender attribution as wired ones. Returns null for anything that is not a plain,
/// unencrypted LLC/SNAP data frame (management/control, null-data, A-MSDU, protected payloads).</summary>
public static class Wifi80211
{
    /// <summary>True when a frame labelled Ethernet is really an 802.11 data frame: some Wi-Fi drivers hand pktmon
    /// raw 802.11 under link type 1. Requires a data-frame control field AND an LLC/SNAP header exactly where 802.11
    /// puts it; for a real Ethernet frame those bytes are inside the IP header, so a false match is implausible.</summary>
    public static bool Looks80211(ReadOnlySpan<byte> f) => ToEthernet(f) is not null;

    public static byte[]? ToEthernet(ReadOnlySpan<byte> f)
    {
        if (f.Length < 24) return null;
        var fc = (ushort)(f[0] | f[1] << 8);
        if (((fc >> 2) & 3) != 2) return null;            // not a data frame
        var subtype = (fc >> 4) & 0xF;
        if ((subtype & 0x4) != 0) return null;             // null / QoS-null: no payload
        // The "protected" bit stays set after the NIC decrypts (seen on a MediaTek Wi-Fi 7 laptop), so it is not a reason
        // to reject; a still-encrypted payload fails the LLC/SNAP check below instead.
        bool toDs = (fc & 0x100) != 0, fromDs = (fc & 0x200) != 0;
        var hdr = toDs && fromDs ? 30 : 24;
        var qos = (subtype & 0x8) != 0;
        if (qos)
        {
            if (f.Length < hdr + 2) return null;
            if ((f[hdr] & 0x80) != 0) return null;         // A-MSDU: several subframes, not one Ethernet frame
            hdr += 2;
            if ((fc & 0x8000) != 0) hdr += 4;              // +HTC
        }
        if (f.Length < hdr + 8 || f[hdr] != 0xAA || f[hdr + 1] != 0xAA || f[hdr + 2] != 0x03) return null;
        // Address offsets: a1=4, a2=10, a3=16, a4=24.
        var daAt = toDs ? 16 : 4;
        var saAt = (toDs, fromDs) switch { (false, false) => 10, (false, true) => 16, (true, false) => 10, _ => 24 };
        ReadOnlySpan<byte> da = f.Slice(daAt, 6), sa = f.Slice(saAt, 6);
        var payload = f[(hdr + 8)..];
        var eth = new byte[14 + payload.Length];
        da.CopyTo(eth);
        sa.CopyTo(eth.AsSpan(6));
        eth[12] = f[hdr + 6];
        eth[13] = f[hdr + 7];
        payload.CopyTo(eth.AsSpan(14));
        return eth;
    }
}
