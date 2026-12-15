using System.Diagnostics.Eventing.Reader;
using Tracewright.Core.Collectors;

namespace Tracewright.Windows;

/// <summary>Uptime since the machine last came up (boot, Fast Startup, or resume from sleep/hibernate).</summary>
public sealed class WindowsUptimeProvider : IUptimeProvider
{
    public TimeSpan Uptime
    {
        get
        {
            var now = DateTimeOffset.Now;
            // TickCount64 counts since the last *cold* boot, including time asleep.
            var coldBoot = now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            var resumes = new[]
            {
                Latest("Microsoft-Windows-Kernel-Boot", 27),           // every boot incl. Fast Startup (boot type)
                Latest("Microsoft-Windows-Power-Troubleshooter", 1),   // returned from a low-power state
            }.OfType<DateTimeOffset>();
            return EffectiveUptime.Compute(now, coldBoot, resumes);
        }
    }

    private static DateTimeOffset? Latest(string provider, int id)
    {
        try
        {
            var q = new EventLogQuery("System", PathType.LogName,
                $"*[System[Provider[@Name='{provider}'] and (EventID={id})]]") { ReverseDirection = true };
            using var reader = new EventLogReader(q);
            using var e = reader.ReadEvent();
            return e?.TimeCreated is { } t ? new DateTimeOffset(t) : null;
        }
        catch (EventLogException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
