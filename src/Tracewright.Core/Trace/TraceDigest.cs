namespace Tracewright.Core.Trace;

/// <summary>What the kernel trace contributed to the evidence. Absent for quick runs: rules then make no trace claims.</summary>
/// <param name="DpcStacks">Sampled-profile stacks inside DPC/ISR: attributes time to the driver doing the work.</param>
public record TraceDigest(double WindowSeconds, DpcIsrDigest? DpcIsr, PacketDigest? Packets, IReadOnlyList<string> Notes,
    DpcStackDigest? DpcStacks = null);
