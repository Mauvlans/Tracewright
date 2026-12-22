using System.Text.Json;

namespace Tracewright.Core.Fixes;

public class FixException(string message) : Exception(message);

/// <summary>Apply → read back → journal; revert → read back equals the original. Never applies anything that is not a
/// proposal of the run's own findings, and never without explicit confirmation.</summary>
public sealed class FixEngine(IEnumerable<IFixAction> actions)
{
    private readonly Dictionary<string, IFixAction> byId = actions.ToDictionary(a => a.Id);
    public const string JournalFile = "fixes.json";

    public static IReadOnlyList<FixJournalEntry> ReadJournal(string runDir)
    {
        var p = Path.Combine(runDir, JournalFile);
        return File.Exists(p) ? JsonSerializer.Deserialize<List<FixJournalEntry>>(File.ReadAllText(p), TracewrightJson.Options) ?? [] : [];
    }

    private static void WriteJournal(string runDir, IReadOnlyList<FixJournalEntry> entries) =>
        File.WriteAllText(Path.Combine(runDir, JournalFile), JsonSerializer.Serialize(entries, TracewrightJson.Options));

    public async Task<FixJournalEntry> ApplyAsync(string runDir, FixProposal p, bool confirmed, Func<DateTimeOffset> now, CancellationToken ct)
    {
        if (!confirmed) throw new FixException("Fixes are applied only with explicit confirmation.");
        if (p.ProposeOnly || !byId.TryGetValue(p.Action!, out var action))
            throw new FixException($"'{p.Title}' is a recommendation; Tracewright does not change this itself.");
        var journal = ReadJournal(runDir).ToList();
        if (journal.Any(j => j.FixId == p.FixId && j.Status == FixStatus.Applied))
            throw new FixException($"'{p.FixId}' is already applied in this run.");

        var before = await action.ReadAsync(p.Target, ct);
        if (action.IsApplied(before)) throw new FixException("Nothing to do: the setting is already in the fixed state.");
        // Backup first: if anything below crashes, the journal still holds the state to revert to.
        var entry = new FixJournalEntry(p.FixId, action.Id, p.Target, before, null, FixStatus.ApplyFailed, now(), "interrupted");
        journal.Add(entry);
        WriteJournal(runDir, journal);
        try
        {
            await action.ApplyAsync(p.Target, ct);
            var after = await action.ReadAsync(p.Target, ct);
            if (!action.IsApplied(after))
            {
                // Read-back failed: the tool said OK but Windows didn't change. Put it back and say so.
                try { await action.RestoreAsync(p.Target, before, CancellationToken.None); } catch { }
                entry = entry with { After = after, Error = "The change did not take effect (read-back shows the old value); restored." };
            }
            else entry = entry with { After = after, Status = FixStatus.Applied, Error = null };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { await action.RestoreAsync(p.Target, before, CancellationToken.None); } catch { }
            entry = entry with { Error = ex.Message };
        }
        journal[^1] = entry;
        WriteJournal(runDir, journal);
        return entry;
    }

    public async Task<FixJournalEntry> RevertAsync(string runDir, string fixId, Func<DateTimeOffset> now, CancellationToken ct)
    {
        var journal = ReadJournal(runDir).ToList();
        var i = journal.FindLastIndex(j => j.FixId == fixId && j.Status is FixStatus.Applied or FixStatus.RevertFailed);
        if (i < 0) throw new FixException($"No applied fix '{fixId}' in this run.");
        var e = journal[i];
        var action = byId.TryGetValue(e.Action, out var a) ? a : throw new FixException($"Unknown fix action '{e.Action}'.");
        FixJournalEntry result;
        try
        {
            await action.RestoreAsync(e.Target, e.Before, ct);
            var now2 = await action.ReadAsync(e.Target, ct);
            result = now2.SameAs(e.Before)
                ? e with { Status = FixStatus.Reverted, RevertedAt = now(), Error = null }
                : e with { Status = FixStatus.RevertFailed, Error = "Read-back after revert does not match the original state." };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = e with { Status = FixStatus.RevertFailed, Error = ex.Message };
        }
        journal[i] = result;
        WriteJournal(runDir, journal);
        return result;
    }
}
