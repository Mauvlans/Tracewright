using System.Globalization;
using System.Text.Json;
using Tracewright.Core.Report;

namespace Tracewright.Core.Presentation;

public record PastRun(string RunDir, ReportDocument Report)
{
    /// <summary>Local start time, decoded from the run id (r-yyyyMMdd-HHmmss[-n]).</summary>
    public DateTime When { get; } = RunId.ToLocalTime(Report.RunId);
}

public static class RunId
{
    public static DateTime ToLocalTime(string runId) =>
        runId.Length >= 17 && DateTime.TryParseExact(runId[2..17], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d) ? d : DateTime.MinValue;
}

public static class RunHistory
{
    /// <summary>Completed runs (those with a readable report.json), newest first. Older report schemas are normalized
    /// (missing gaps → empty, missing gate → 15 min) so every past run can be opened.</summary>
    public static IReadOnlyList<PastRun> Load(string root)
    {
        if (!Directory.Exists(root)) return [];
        var runs = new List<PastRun>();
        foreach (var dir in Directory.EnumerateDirectories(root, "r-*"))
        {
            var file = Path.Combine(dir, "report.json");
            if (!File.Exists(file)) continue;
            try
            {
                var r = JsonSerializer.Deserialize<ReportDocument>(File.ReadAllText(file), TracewrightJson.Options);
                if (r is null) continue;
                r = r with
                {
                    Gaps = r.Gaps ?? [],
                    Findings = r.Findings ?? [],
                    Machine = r.Machine.GateMinutes > 0 ? r.Machine : r.Machine with { GateMinutes = 15 },
                };
                runs.Add(new PastRun(dir, r));
            }
            catch (JsonException) { }
        }
        return runs.OrderByDescending(r => Path.GetFileName(r.RunDir), StringComparer.Ordinal).ToArray();
    }
}
