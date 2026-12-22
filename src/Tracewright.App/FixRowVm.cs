using System.Windows;
using System.Windows.Media;
using Tracewright.Core.Fixes;

namespace Tracewright.App;

public sealed class FixRowVm(FixProposal p, FixJournalEntry? last, Brush good, Brush bad, Brush accent, Brush subtle)
{
    public string FixId => p.FixId;
    public string Title => p.Title;
    public string Why => p.Why;
    public string Meta => $"{p.RuleId} · risk {p.Risk.ToString().ToLowerInvariant()}" + (p.ResetsNetwork ? " · network drops for a few seconds" : "");
    private FixStatus? Status => last?.Status;
    public string StatusLabel => p.ProposeOnly ? "Recommendation" : Status switch
    {
        FixStatus.Applied => "Applied",
        FixStatus.Reverted => "Undone",
        FixStatus.ApplyFailed => "Failed",
        FixStatus.RevertFailed => "Undo failed",
        _ => "Not applied",
    };
    public Brush StatusBrush => p.ProposeOnly ? subtle : Status switch
    {
        FixStatus.Applied => good,
        FixStatus.ApplyFailed or FixStatus.RevertFailed => bad,
        _ => accent,
    };
    public Visibility ApplyVisibility => !p.ProposeOnly && Status is not (FixStatus.Applied or FixStatus.RevertFailed) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RevertVisibility => Status is FixStatus.Applied or FixStatus.RevertFailed ? Visibility.Visible : Visibility.Collapsed;
    public string Note => Status switch
    {
        FixStatus.Applied => $"Applied {last!.At.LocalDateTime:g}. Before: {FixCatalog.Describe(last.Action, last.Before)}.",
        FixStatus.Reverted => $"Undone {last!.RevertedAt?.LocalDateTime:g}; the original setting is back.",
        FixStatus.ApplyFailed or FixStatus.RevertFailed => last!.Error ?? "",
        _ => "",
    };
    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}
