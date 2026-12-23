using System.Globalization;
using System.Text.RegularExpressions;

namespace Tracewright.Core.Reasoning;

/// <summary>Spec §5.7 guardrail: the model narrates, it never decides. A narrative is rejected if it references a finding
/// the rules didn't produce, leaves out a cause, cites a number or a driver/IP that isn't in the facts, or blames
/// something on a run with no findings.</summary>
public static partial class NarrationGuard
{
    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b|\b[0-9a-f]{2}(?::[0-9a-f]{2}){5}\b|\b[\w-]+\.(?:sys|exe|dll)\b|\bfe80::[0-9a-f:]+\b", RegexOptions.IgnoreCase)]
    private static partial Regex NameRx();
    [GeneratedRegex(@"(?<![\w.])\d{1,3}(?:,\d{3})+(?:\.\d+)?(?![\w])|(?<![\w.])\d+(?:\.\d+)?(?![\w])")]
    private static partial Regex NumberRx();
    [GeneratedRegex(@"\b(?:caused by|is causing|was causing|the cause|culprit|to blame|is responsible|due to|because of|might be slow|may be slow)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BlameRx();

    // Eval findings (docs/verification/M5.md): models said "the PC had not been up long enough" on a 5120-minute run,
    // told users to restart, echoed field names ("preGate is false") and rule ids. None of that is in a number or a name,
    // so these are checked separately.
    [GeneratedRegex(@"\bnot (?:been )?up (?:for )?long enough\b|\bless than \d+ minutes\b|\btoo soon\b|\bonly been up\b|\brecently (?:restarted|started|woke)|\b(?:was |were )?run recently\b|\bran recently\b|\bshort for\b|\bshort time\b|\brun it again later\b|\bcheck(?:ed)? again later\b", RegexOptions.IgnoreCase)]
    private static partial Regex TooSoonRx();
    [GeneratedRegex(@"\b(?:restart|reboot)(?:ed|ing)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex RestartRx();
    // Field names of NarrationFacts and rule ids. (Not "any camelCase": protocol names like mDNS come from the evidence.)
    [GeneratedRegex(@"\b(?:preGate|uptimeMinutes|gateMinutes|findingIds|topInterruptDrivers|broadcastSenders|aiWorkloads|verdictDetail|percentOfCpu|packetsPerSecond|sharePercent|busiestProcesses|knownAs|percentOfPc|remoteSession|pictureQualityPercent|framesDrawnPerSecond|framesSentPerSecond|roundTripMs|secondsWithScreenChanges)\b|\b(?:NET|CPU|AI|IDLE|RDP)-\d{3}\b", RegexOptions.IgnoreCase)]
    private static partial Regex JargonRx();
    [GeneratedRegex(@"(?<!\bno )(?<!\bany )\bproblem (?:was |is )?(?:found|detected)\b|\bslow because\b|\bmain cause\b", RegexOptions.IgnoreCase)]
    private static partial Regex ProblemClaimRx();

    // First Windows 365 field run: the model wrote "The check found no problem" on an inconclusive run (the screen never
    // changed), because the prompt said so for runs without findings.
    [GeneratedRegex(@"\b(?:found no (?:problem|issue)s?|no (?:problem|issue)s? (?:was |were )?(?:found|detected)|did(?: not|n't) find (?:a |any )?(?:problem|issue)|nothing (?:is |was )?wrong|(?:is|are|was|were|looks?|seems?) (?:normal|healthy|fine)|all (?:checked )?(?:factors|checks|signals) (?:are |were )?(?:normal|fine|ok))\b", RegexOptions.IgnoreCase)]
    private static partial Regex AllClearRx();

    public static IEnumerable<string> NamesIn(string text) => NameRx().Matches(text).Select(m => m.Value.TrimEnd('.'));

    public static IEnumerable<double> NumbersIn(string text) =>
        NumberRx().Matches(NameRx().Replace(text, " ")).Select(m => double.Parse(m.Value.Replace(",", ""), CultureInfo.InvariantCulture));

    public static IReadOnlyList<string> Check(string narrative, IReadOnlyList<string> findingIds, NarrationFacts facts)
    {
        var problems = new List<string>();
        if (narrative.Length < 40) problems.Add("narrative is too short");
        if (narrative.Length > 1200) problems.Add("narrative is longer than 1200 characters");
        var fired = facts.Findings.Select(f => f.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in findingIds.Where(id => !fired.Contains(id))) problems.Add($"references finding {id}, which the rules did not produce");
        // Every finding must be covered: an eval model said "no clear cause, no network issues" on a run whose only
        // finding was a contributing one.
        foreach (var f in facts.Findings.Where(f => !findingIds.Contains(f.Id, StringComparer.OrdinalIgnoreCase)))
            problems.Add(f.Kind == "Cause" ? $"leaves out the cause {f.Id}" : $"leaves out the contributing finding {f.Id}");
        if (facts.Findings.Count == 0 && BlameRx().IsMatch(narrative)) problems.Add("blames a cause although the rules found none");
        if (facts.Findings.Count == 0 && ProblemClaimRx().IsMatch(narrative)) problems.Add("claims a problem although the rules found none");
        if (facts.Verdict == "Inconclusive" && AllClearRx().IsMatch(narrative))
            problems.Add("says nothing was wrong, but the check was inconclusive");
        if (!facts.PreGate && TooSoonRx().IsMatch(narrative))
            problems.Add($"says the PC had not been up long enough, but it had been up {facts.UptimeMinutes:0} minutes");
        if (!facts.PreGate && RestartRx().IsMatch(narrative)) problems.Add("tells the user to restart, which no finding calls for");
        foreach (var j in JargonRx().Matches(NameRx().Replace(narrative, " ")).Select(m => m.Value).Distinct())
            problems.Add($"uses the internal name '{j}' instead of plain words");

        var names = facts.Names();
        foreach (var n in NamesIn(narrative).Where(n => !names.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            problems.Add($"names {n}, which is not in the evidence");

        var allowed = facts.Numbers();
        foreach (var m in NumberRx().Matches(NameRx().Replace(narrative, " ")).Select(m => m.Value).Distinct())
        {
            var v = double.Parse(m.Replace(",", ""), CultureInfo.InvariantCulture);
            if (v <= 10 && v == Math.Floor(v)) continue; // small counts ("two steps", "CPU 0", "1 of 3") are not claims
            var decimals = m.Contains('.') ? m.Length - m.IndexOf('.') - 1 : 0;
            var tolerance = 0.5 * Math.Pow(10, -decimals) + 1e-9;
            if (!allowed.Any(a => Math.Abs(a - v) <= tolerance)) problems.Add($"cites {m}, which is not in the evidence");
        }
        return problems;
    }
}
