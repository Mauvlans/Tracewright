using Tracewright.Core.Model;

namespace Tracewright.Core.Engine;

/// <summary>Thrown when evidence collection itself fails (exit 50). Everything else unexpected is exit 1.</summary>
public sealed class CaptureFailedException(string message, Exception? inner = null) : Exception(message, inner);

public static class ExitCodes
{
    public const int Healthy = 0, Error = 1, Finding = 10, Inconclusive = 20, NeedsAdmin = 30, GateNotMet = 40, CaptureFailed = 50;

    public static int From(IReadOnlyList<Finding> findings, bool preGate, bool hasGaps = false) =>
        findings.Any(f => f.Kind == FindingKind.Cause) ? Finding :
        findings.Any(f => f.Kind == FindingKind.Contributing) || hasGaps ? Inconclusive :
        preGate ? GateNotMet : Healthy;

    public static int ForException(Exception ex) => ex is CaptureFailedException ? CaptureFailed : Error;
}

public static class ErrorDocument
{
    public static string Serialize(Exception ex) => System.Text.Json.JsonSerializer.Serialize(
        new { schemaVersion = "1", exitCode = ExitCodes.ForException(ex), error = ex.Message, type = ex.GetType().Name },
        TracewrightJson.Options);
}
