using System.Diagnostics;

namespace Tracewright.Windows;

internal static class ProcessRunner
{
    /// <summary>Runs a tool and returns stdout. Throws with stderr/exit code on failure so callers can mark the section unavailable.</summary>
    public static async Task<string> RunAsync(string file, string args, CancellationToken ct, int timeoutMs = 60_000)
    {
        if (!Path.IsPathFullyQualified(file)) throw new ArgumentException($"Tool path must be absolute: {file}", nameof(file));
        var psi = new ProcessStartInfo(file, args)
        {
            WorkingDirectory = SystemTools.System32,
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = p.StandardError.ReadToEndAsync(cts.Token);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"{file} exited {p.ExitCode}: {(await stderr).Trim()} {(await stdout).Trim()}".Trim());
        return await stdout;
    }

    /// <summary>Like <see cref="RunAsync"/> but returns the exit code instead of throwing on non-zero. A timeout (as opposed
    /// to caller cancellation) throws <see cref="TimeoutException"/> so it is never mistaken for the user cancelling.</summary>
    public static async Task<(int ExitCode, string Output)> RunWithExitCodeAsync(string file, string args, CancellationToken ct, int timeoutMs = 60_000)
    {
        if (!Path.IsPathFullyQualified(file)) throw new ArgumentException($"Tool path must be absolute: {file}", nameof(file));
        var psi = new ProcessStartInfo(file, args)
        {
            WorkingDirectory = SystemTools.System32,
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = p.StandardError.ReadToEndAsync(cts.Token);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"{Path.GetFileName(file)} did not finish within {timeoutMs / 1000} s.");
        }
        return (p.ExitCode, ((await stdout) + "\n" + (await stderr)).Trim());
    }

    public static Task<string> PowerShellAsync(string command, CancellationToken ct) =>
        RunAsync(SystemTools.PowerShell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" +
            "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + command.Replace("\"", "\\\"") + "\"", ct);
}
