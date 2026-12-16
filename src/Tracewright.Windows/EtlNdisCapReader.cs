using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;

namespace Tracewright.Windows;

/// <summary>Frames from a <c>netsh trace start capture=yes</c> ETL (Microsoft-Windows-NDIS-PacketCapture, event 1001
/// "PacketFragment": MiniportIfIndex, LowerIfIndex, FragmentSize, Fragment). Used when pktmon is owned by another tool,
/// e.g. Microsoft Defender for Endpoint's network detection (SenseNdr).</summary>
public static class EtlNdisCapReader
{
    private static readonly Guid NdisPacketCapture = new("2ED6006E-4729-4609-B423-3EE7BCD678EF");

    public static List<ReadOnlyMemory<byte>> ReadFrames(string etlPath, out double windowSeconds)
    {
        var frames = new List<ReadOnlyMemory<byte>>();
        using var source = new ETWTraceEventSource(etlPath);
        var parser = new RegisteredTraceEventParser(source);
        parser.All += e =>
        {
            if (e.ProviderGuid != NdisPacketCapture || (int)e.ID != 1001) return;
            var idx = e.PayloadIndex("Fragment");
            if ((idx >= 0 ? e.PayloadValue(idx) : e.PayloadValue(3)) is byte[] b && b.Length >= 14) frames.Add(b);
        };
        source.Process();
        windowSeconds = (source.SessionEndTime - source.SessionStartTime).TotalSeconds;
        return frames;
    }
}
