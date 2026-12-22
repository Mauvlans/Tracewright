using Tracewright.Core.Model;

namespace Tracewright.Core.Fixes;

public enum FixRisk { Low, Medium, High }

/// <summary>A fix Tracewright can offer for a finding. <see cref="Action"/> null = proposed only (vendor or off-box action,
/// nothing Tracewright changes); otherwise the id of an <see cref="IFixAction"/> that can apply AND revert it.</summary>
/// <param name="Target">What the action changes, e.g. {adapter: "Ethernet"} or {adapter, componentId}. Passed to the
/// action as data only; actions validate it against what Windows reports before touching anything.</param>
public record FixProposal(string FixId, string RuleId, string Title, string Why, FixRisk Risk, string? Action,
    IReadOnlyDictionary<string, string> Target, bool ResetsNetwork = false, string? Link = null)
{
    public bool ProposeOnly => Action is null;
}

/// <summary>The measured state of the setting a fix changes, as plain key/values (e.g. {"enabled": "False"}).</summary>
public record FixState(IReadOnlyDictionary<string, string> Values)
{
    public static FixState Of(params (string Key, string Value)[] kv) => new(kv.ToDictionary(x => x.Key, x => x.Value));
    public bool SameAs(FixState other) =>
        Values.Count == other.Values.Count && Values.All(kv => other.Values.TryGetValue(kv.Key, out var v) && v == kv.Value);
}

public enum FixStatus { Applied, ApplyFailed, Reverted, RevertFailed }

/// <summary>One journal line per apply/revert. The "before" state is written to disk BEFORE the change is made, so a
/// crash mid-apply still leaves what is needed to revert.</summary>
public record FixJournalEntry(string FixId, string Action, IReadOnlyDictionary<string, string> Target, FixState Before,
    FixState? After, FixStatus Status, DateTimeOffset At, string? Error = null, DateTimeOffset? RevertedAt = null);

/// <summary>A reversible change. Implementations must be idempotent: applying when already applied is a no-op.</summary>
public interface IFixAction
{
    string Id { get; }
    /// <summary>Throws if the target doesn't exist or isn't in a state this action understands.</summary>
    Task<FixState> ReadAsync(IReadOnlyDictionary<string, string> target, CancellationToken ct);
    /// <summary>The state <see cref="ApplyAsync"/> must produce (read-back check).</summary>
    bool IsApplied(FixState state);
    Task ApplyAsync(IReadOnlyDictionary<string, string> target, CancellationToken ct);
    Task RestoreAsync(IReadOnlyDictionary<string, string> target, FixState before, CancellationToken ct);
}
