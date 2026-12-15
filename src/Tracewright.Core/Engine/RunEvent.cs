namespace Tracewright.Core.Engine;

public static class RunEventKind
{
    public const string StepStart = "step-start", StepEnd = "step-end", Tick = "tick", Finding = "finding";
}

/// <summary>One event stream drives both the CLI and (later) the GUI.</summary>
public record RunEvent(string Kind, string Message, object? Data = null, TimeSpan? Elapsed = null, bool Warning = false);

public record DiagnoseRequest(string Symptom, string Depth, bool KeepTrace = false);
