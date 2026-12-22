using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

/// <summary>Windows' kernel ("System" process) is busy outside DPC/ISR: drivers doing work in kernel worker threads. The
/// process CPU time says how much; the kernel trace (standard depth) names the driver whose code is on those threads'
/// stacks. DPC/ISR time is not here (it is CPU-001's).</summary>
public sealed class Idle002KernelThreads : IRule
{
    public string Id => "IDLE-002";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        if (e.Processes is not { Unavailable: null } ps) return null;
        var sys = ps.Top.FirstOrDefault(p => p.Pid == 4);
        if (sys is null || sys.Cores < t.Idle002.SystemCores) return null;
        var source = $"Process CPU time · {ps.WindowSeconds:0} s";
        var items = new List<EvidenceItem> { new("CPU used by the Windows kernel (System process, cores)", sys.Cores, t.Idle002.SystemCores, source) };

        // Name a driver only when the trace's System-thread samples point at one non-Windows-core module.
        string? driver = null;
        if (e.Trace?.SystemThreads is { DpcIsrSamples: > 0 } st)
        {
            var mod = st.Modules.FirstOrDefault(m => !Cpu001DpcHog.Dispatchers.Contains(m.Module) && !CoreModules.Contains(m.Module));
            if (mod is not null && mod.InclusivePercentOfDpcIsr >= t.Idle002.DriverSharePercent)
            {
                driver = mod.Module;
                var third = e.Inventory.Drivers.FirstOrDefault(d => string.Equals(d.Path[(d.Path.LastIndexOfAny(['\\', '/']) + 1)..], mod.Module, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(d.Name + ".sys", mod.Module, StringComparison.OrdinalIgnoreCase));
                items.Add(new($"Share of kernel-thread CPU samples with {mod.Module} on the stack (%)", mod.InclusivePercentOfDpcIsr,
                    t.Idle002.DriverSharePercent, $"Trace: CPU samples in System threads ({st.DpcIsrSamples:N0})" + (third?.ThirdParty == true ? " · third-party driver" : "")));
            }
        }
        var title = driver is null
            ? $"The Windows kernel is keeping the CPU busy while idle ({sys.Cores:0.##} of a core)" +
              (e.Trace?.SystemThreads is null ? ": run the standard check to name the driver" : "")
            : $"Driver {driver} is keeping the CPU busy in kernel threads while idle ({sys.Cores:0.##} of a core)";
        return new Finding(Id, title, FindingKind.Cause, driver is null ? 2 : 4, items, driver);
    }

    /// <summary>Kernel plumbing that sits on almost every worker-thread stack (file system, storage, ETW itself) and so
    /// never identifies who asked for the work.</summary>
    public static readonly IReadOnlySet<string> CoreModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "fltmgr.sys", "ntfs.sys", "cng.sys", "ksecdd.sys", "clfs.sys", "ci.dll", "msrpc.sys", "fwpkclnt.sys", "tcpip.sys",
          "afd.sys", "netio.sys", "volmgr.sys", "partmgr.sys", "disk.sys", "classpnp.sys", "pdc.sys", "werkernel.sys",
          "wpr.sys", "tm.sys", "spaceport.sys", "volsnap.sys", "mountmgr.sys", "iorate.sys", "cldflt.sys" };
}
