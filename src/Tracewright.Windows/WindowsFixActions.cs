using Tracewright.Core.Fixes;

namespace Tracewright.Windows;

/// <summary>Built-in fix actions. No loose scripts: each action is a fixed in-box cmdlet with a validated, quoted argument,
/// so there is nothing on disk for anyone to tamper with between "propose" and "apply".</summary>
public static class WindowsFixActions
{
    public static IFixAction[] All => [new RssEnable(), new NdisFilterUnbind()];

    /// <summary>PowerShell single-quoted literal. Names come from Windows itself (inventory), but are still escaped.</summary>
    internal static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    private static string Arg(IReadOnlyDictionary<string, string> t, string key) =>
        t.TryGetValue(key, out var v) && v.Length is > 0 and < 256 && !v.Any(char.IsControl) ? v : throw new FixException($"Invalid fix target '{key}'.");

    private static async Task<bool> ReadBool(string script, CancellationToken ct)
    {
        var o = (await ProcessRunner.PowerShellAsync(script, ct)).Trim();
        return o.Equals("True", StringComparison.OrdinalIgnoreCase) ? true
            : o.Equals("False", StringComparison.OrdinalIgnoreCase) ? false
            : throw new FixException($"Unexpected read-back: '{o}'.");
    }

    private sealed class RssEnable : IFixAction
    {
        public string Id => FixCatalog.RssEnable;
        public async Task<FixState> ReadAsync(IReadOnlyDictionary<string, string> t, CancellationToken ct) =>
            FixState.Of(("enabled", (await ReadBool($"(Get-NetAdapterRss -Name {Q(Arg(t, "adapter"))} -ErrorAction Stop).Enabled", ct)).ToString()));
        public bool IsApplied(FixState s) => s.Values.GetValueOrDefault("enabled") == "True";
        public Task ApplyAsync(IReadOnlyDictionary<string, string> t, CancellationToken ct) =>
            ProcessRunner.PowerShellAsync($"Enable-NetAdapterRss -Name {Q(Arg(t, "adapter"))} -ErrorAction Stop", ct);
        public Task RestoreAsync(IReadOnlyDictionary<string, string> t, FixState before, CancellationToken ct) =>
            ProcessRunner.PowerShellAsync($"{(IsApplied(before) ? "Enable" : "Disable")}-NetAdapterRss -Name {Q(Arg(t, "adapter"))} -ErrorAction Stop", ct);
    }

    private sealed class NdisFilterUnbind : IFixAction
    {
        public string Id => FixCatalog.NdisFilterUnbind;
        private static string Target(IReadOnlyDictionary<string, string> t) => $"-Name {Q(Arg(t, "adapter"))} -ComponentID {Q(Arg(t, "componentId"))}";
        public async Task<FixState> ReadAsync(IReadOnlyDictionary<string, string> t, CancellationToken ct) =>
            FixState.Of(("bound", (await ReadBool($"(Get-NetAdapterBinding {Target(t)} -ErrorAction Stop).Enabled", ct)).ToString()));
        public bool IsApplied(FixState s) => s.Values.GetValueOrDefault("bound") == "False";
        public Task ApplyAsync(IReadOnlyDictionary<string, string> t, CancellationToken ct) =>
            ProcessRunner.PowerShellAsync($"Disable-NetAdapterBinding {Target(t)} -ErrorAction Stop", ct);
        public Task RestoreAsync(IReadOnlyDictionary<string, string> t, FixState before, CancellationToken ct) =>
            ProcessRunner.PowerShellAsync($"{(IsApplied(before) ? "Disable" : "Enable")}-NetAdapterBinding {Target(t)} -ErrorAction Stop", ct);
    }
}
