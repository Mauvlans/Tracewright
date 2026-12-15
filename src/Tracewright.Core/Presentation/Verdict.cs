using Tracewright.Core.Engine;

namespace Tracewright.Core.Presentation;

public enum Tone { Good, Warn, Bad }

public record Verdict(string Title, string Detail, Tone Tone)
{
    public static Verdict From(int exitCode) => exitCode switch
    {
        ExitCodes.Healthy => new("No problems found", "Everything Tracewright checked for this symptom looks normal.", Tone.Good),
        ExitCodes.Finding => new("Problem found", "Tracewright found a likely cause. Details and next steps are below.", Tone.Bad),
        ExitCodes.Inconclusive => new("Inconclusive", "Some signals were off, or some evidence couldn't be collected, so a clear cause can't be named.", Tone.Warn),
        ExitCodes.GateNotMet => new("Too soon after start-up", "This PC started or woke up less than 15 minutes ago. Many problems hide right after a restart, so run it again in a few minutes.", Tone.Warn),
        ExitCodes.NeedsAdmin => new("Administrator rights needed", "Tracewright needs to run as administrator to read drivers and performance counters.", Tone.Warn),
        ExitCodes.CaptureFailed => new("Couldn't collect evidence", "Windows didn't provide the performance data Tracewright needs.", Tone.Bad),
        _ => new("Something went wrong", "Tracewright hit an unexpected error.", Tone.Bad),
    };
}
