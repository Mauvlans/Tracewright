namespace Tracewright.Core.Trace;

/// <summary>What the kernel trace contributed to the evidence. Absent for quick runs: rules then make no trace claims.</summary>
public record TraceDigest(double WindowSeconds, DpcIsrDigest? DpcIsr, PacketDigest? Packets, IReadOnlyList<string> Notes);
