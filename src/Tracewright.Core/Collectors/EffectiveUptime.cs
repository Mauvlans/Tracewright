namespace Tracewright.Core.Collectors;

/// <summary>Time since the machine last came up: the later of boot and the most recent resume (sleep, hibernate,
/// Fast Startup). TickCount64 is wrong for this: it keeps counting through sleep and Fast Startup doesn't reset it.</summary>
public static class EffectiveUptime
{
    public static TimeSpan Compute(DateTimeOffset now, DateTimeOffset lastBoot, IEnumerable<DateTimeOffset> resumes)
    {
        var start = resumes.Where(r => r <= now).Append(lastBoot).Max();
        return now - start;
    }
}
