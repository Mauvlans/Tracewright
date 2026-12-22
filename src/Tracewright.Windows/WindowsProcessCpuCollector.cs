using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Tracewright.Core.Collectors;

namespace Tracewright.Windows;

/// <summary>CPU time per process over a window, from one NtQuerySystemInformation(SystemProcessInformation) snapshot at
/// each end. That call needs no process handles, so protected processes (Defender's MsMpEng, the System process) are
/// measured like everything else. svchost.exe is broken out by the services it hosts.</summary>
public sealed class WindowsProcessCpuCollector : IProcessCpuCollector
{
    public async Task<ProcessCpuSnapshot> CollectAsync(TimeSpan window, CancellationToken ct)
    {
        try
        {
            var me = Environment.ProcessId;
            var start = Snapshot();
            var sw = Stopwatch.StartNew();
            var interactive = Process.GetCurrentProcess().SessionId != 0;
            var activeSeconds = 0;
            while (sw.Elapsed < window)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                if (interactive && SecondsSinceInput() < 1.5) activeSeconds++;
            }
            var end = Snapshot();
            var elapsed = sw.Elapsed;

            // Our own process tree (wpr/pktmon/powershell helpers we start) and our tools by name.
            var parents = end.ToDictionary(kv => kv.Key, kv => kv.Value.Parent);
            bool Ours(int pid)
            {
                for (var i = 0; i < 8 && pid > 4; i++)
                {
                    if (pid == me) return true;
                    if (!parents.TryGetValue(pid, out var parent) || parent == pid) return false;
                    pid = parent;
                }
                return false;
            }
            bool Excluded(int pid, string name) =>
                Ours(pid) || ProcessCpuMath.OwnTools.Contains(Strip(name), StringComparer.OrdinalIgnoreCase);

            var services = await ServicesByPidAsync(ct);
            var snap = ProcessCpuMath.Build(
                start.ToDictionary(kv => kv.Key, kv => (kv.Value.Name, kv.Value.Cpu)),
                end.ToDictionary(kv => kv.Key, kv => (kv.Value.Name, kv.Value.Cpu)),
                elapsed, Environment.ProcessorCount, Excluded,
                pid => services.TryGetValue(pid, out var s) ? s : [],
                Describe, interactive ? activeSeconds : null);
            return snap;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProcessCpuSnapshot(window.TotalSeconds, Environment.ProcessorCount, 0, 0, [], null, ex.Message);
        }
    }

    private static string Strip(string n) => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;

    private static (string? Company, string? Description) Describe(int pid)
    {
        try
        {
            var path = ImagePath(pid);
            if (path is null || !File.Exists(path)) return (null, null);
            var v = FileVersionInfo.GetVersionInfo(path);
            return (Blank(v.CompanyName), Blank(v.FileDescription));
        }
        catch { return (null, null); }
        static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    private static async Task<Dictionary<int, IReadOnlyList<string>>> ServicesByPidAsync(CancellationToken ct)
    {
        try
        {
            var json = await ProcessRunner.RunAsync(SystemTools.PowerShell,
                "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Service -Filter 'ProcessId <> 0' | Select-Object Name,ProcessId | ConvertTo-Json -Compress\"",
                ct, timeoutMs: 60_000);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToArray() : [doc.RootElement];
            return items.Where(i => i.TryGetProperty("ProcessId", out _))
                .GroupBy(i => i.GetProperty("ProcessId").GetInt32())
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(i => i.GetProperty("Name").GetString() ?? "").Where(n => n.Length > 0).Order().ToArray());
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return []; } // names only; CPU numbers stand without them
    }

    // ---- native ----
    private readonly record struct Proc(string Name, TimeSpan Cpu, int Parent);

    private static Dictionary<int, Proc> Snapshot()
    {
        var size = 1 << 20;
        for (var attempt = 0; attempt < 6; attempt++, size *= 2)
        {
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(5 /* SystemProcessInformation */, buf, size, out var needed);
                if (status == unchecked((int)0xC0000004)) { size = Math.Max(size, needed + 65536) / 2; continue; } // length mismatch
                if (status != 0) throw new InvalidOperationException($"NtQuerySystemInformation failed: 0x{status:X8}");
                var result = new Dictionary<int, Proc>();
                var offset = 0;
                while (true)
                {
                    var p = buf + offset;
                    // SYSTEM_PROCESS_INFORMATION (x64): UserTime @40, KernelTime @48, ImageName @56 (UNICODE_STRING),
                    // UniqueProcessId @80, InheritedFromUniqueProcessId @88.
                    var user = Marshal.ReadInt64(p, 40);
                    var kernel = Marshal.ReadInt64(p, 48);
                    var len = (ushort)Marshal.ReadInt16(p, 56);
                    var namePtr = Marshal.ReadIntPtr(p, 64);
                    var pid = (int)Marshal.ReadIntPtr(p, 80);
                    var parent = (int)Marshal.ReadIntPtr(p, 88);
                    var name = pid == 0 ? "Idle" : namePtr == IntPtr.Zero ? $"pid {pid}" : Marshal.PtrToStringUni(namePtr, len / 2);
                    result[pid] = new Proc(name, TimeSpan.FromTicks(user + kernel), parent);
                    var next = Marshal.ReadInt32(p, 0);
                    if (next == 0) break;
                    offset += next;
                }
                return result;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        throw new InvalidOperationException("process list kept growing; could not snapshot it");
    }

    private static double SecondsSinceInput()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info) ? (unchecked((uint)Environment.TickCount) - info.dwTime) / 1000.0 : double.MaxValue;
    }

    private static string? ImagePath(int pid)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new char[1024];
            var n = sb.Length;
            return QueryFullProcessImageName(h, 0, sb, ref n) ? new string(sb, 0, n) : null;
        }
        finally { CloseHandle(h); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int needed);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr h, int flags, char[] name, ref int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
