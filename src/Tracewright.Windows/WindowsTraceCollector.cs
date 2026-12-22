using Tracewright.Core.Trace;

namespace Tracewright.Windows;

/// <summary>WPR (DPC/ISR) + pktmon (packet headers) over the same window, then digest and delete the raw files.
/// Both sessions are always stopped/cancelled in finally, including on cancellation.</summary>
public sealed class WindowsTraceCollector(string contentDir) : ITraceCollector
{
    private const int PktSizeBytes = 128;   // Ethernet + IP + UDP/TCP headers; payload is truncated away
    private const int PktFileMb = 256;

    public async Task<TraceDigest> CaptureAsync(TimeSpan window, string? keepRawIn, CancellationToken ct, bool capturePackets = true)
    {
        var notes = new List<string>();
        var dir = Path.Combine(Path.GetTempPath(), "tracewright-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var etl = Path.Combine(dir, "kernel.etl");
        var pktEtl = Path.Combine(dir, "packets.etl");
        var pcap = Path.Combine(dir, "packets.pcapng");
        bool wprOn = false, pktOn = false, wprStopped = false, pktStopped = false, ndisOn = false, ndisStopped = false;
        var ndisEtl = Path.Combine(dir, "packets-ndis.etl");
        var pktClock = new System.Diagnostics.Stopwatch();
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(dir)!);
            if (drive.AvailableFreeSpace < 2L * 1024 * 1024 * 1024)
                return new TraceDigest(window.TotalSeconds, null, null, [$"less than 2 GB free on {drive.Name}"]);

            var wprStatus = await Run("wpr.exe", "-status", ct, ok: [0, 1]);
            if (!wprStatus.Contains("not recording", StringComparison.OrdinalIgnoreCase))
                notes.Add("another WPR recording is active; DPC/ISR trace skipped");
            else
            {
                var profile = Path.Combine(contentDir, "wprp", "tracewright.wprp");
                WriteLock();
                await Run("wpr.exe", $"-start \"{profile}!Tracewright\" -filemode", ct);
                wprOn = true;
            }
            // Packet capture only when the playbook needs it (cpu-idle does not: no pktmon/netsh overhead in its numbers).
            if (capturePackets)
            {
                // pktmon allows one session. Ours left over (temp path contains "tracewright-") is stopped; anyone else's is
                // left alone and reported (seen on a real PC: "Packet Monitor is already started").
                var pktStatus = await Run("pktmon.exe", "status", ct, ok: [0, 1]);
                var pktBusy = !pktStatus.Contains("not running", StringComparison.OrdinalIgnoreCase);
                if (pktBusy && pktStatus.Contains("tracewright-", StringComparison.OrdinalIgnoreCase))
                {
                    await Run("pktmon.exe", "stop", ct, ok: [0, 1]);
                    pktBusy = false;
                }
                if (pktBusy)
                {
                    // Never stop someone else's pktmon (on Adam's PC it is Microsoft Defender for Endpoint: filters named
                    // "SenseNdr"). Use the separate NDIS capture driver via netsh trace instead; verified to coexist.
                    var owner = pktStatus.Contains("SenseNdr", StringComparison.OrdinalIgnoreCase) ? "Microsoft Defender for Endpoint" : "another tool";
                    try
                    {
                        var netshStatus = await Run("netsh.exe", "trace show status", ct, ok: [0, 1]);
                        if (!netshStatus.Contains("no trace session", StringComparison.OrdinalIgnoreCase) &&
                            !netshStatus.Contains("There is no trace", StringComparison.OrdinalIgnoreCase))
                            notes.Add($"pktmon is in use by {owner} and a netsh trace session is already running; packet trace skipped");
                        else
                        {
                            WriteLock();
                            await Run("netsh.exe", $"trace start capture=yes report=disabled correlation=disabled packettruncatebytes={PktSizeBytes} " +
                                $"maxsize={PktFileMb} overwrite=yes tracefile=\"{ndisEtl}\"", ct, timeoutMs: 120_000);
                            ndisOn = true;
                            pktClock.Start();
                            notes.Add($"pktmon is in use by {owner} (left untouched); packets captured with the NDIS capture driver instead");
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("NDIS packet capture could not start: " + ex.Message); }
                }
                else try
                {
                    await Run("pktmon.exe", $"start --capture --comp nics --pkt-size {PktSizeBytes} --file-name \"{pktEtl}\" --file-size {PktFileMb}", ct);
                    pktOn = true;
                    pktClock.Start();
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("pktmon could not start: " + ex.Message); }
            }

            await Task.Delay(window, ct);

            if (pktOn) { await Run("pktmon.exe", "stop", CancellationToken.None); pktClock.Stop(); pktStopped = true; }
            if (ndisOn) { await Run("netsh.exe", "trace stop", CancellationToken.None, timeoutMs: 600_000); pktClock.Stop(); ndisStopped = true; }
            if (wprOn) { await Run("wpr.exe", $"-stop \"{etl}\"", CancellationToken.None, timeoutMs: 600_000); wprStopped = true; }

            DpcIsrDigest? dpc = null;
            DpcStackDigest? stacks = null, systemThreads = null;
            PacketDigest? packets = null;
            if (wprStopped)
                try { (dpc, stacks, systemThreads) = EtlDpcIsrReader.ReadAll(etl); }
                catch (Exception ex) { notes.Add("kernel trace could not be read: " + ex.Message); }
            if (pktStopped)
                try
                {
                    await Run("pktmon.exe", $"etl2pcap \"{pktEtl}\" --out \"{pcap}\"", CancellationToken.None, timeoutMs: 600_000);
                    using var fs = File.OpenRead(pcap);
                    var localMacs = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                        .Select(n => n.GetPhysicalAddress().ToString()).Where(m => m.Length == 12);
                    // Rates use the time pktmon actually captured (start/stop take seconds), not the nominal window:
                    // on the VM the nominal window under-reported a 5000 pkt/s flood as 4438 pkt/s.
                    var pst = new PcapngStats();
                    packets = PacketDigest.FromFrames(PcapngReader.ReadFrames(fs, pst), Math.Round(pktClock.Elapsed.TotalSeconds, 1), localMacs);
                    notes.AddRange(LinkNotes(pst));
                }
                catch (Exception ex) { notes.Add("packet trace could not be read: " + ex.Message); }
            if (ndisStopped)
                try
                {
                    var frames = EtlNdisCapReader.ReadFrames(ndisEtl, out _);
                    var localMacs = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                        .Select(n => n.GetPhysicalAddress().ToString()).Where(m => m.Length == 12);
                    packets = PacketDigest.FromFrames(frames, Math.Round(pktClock.Elapsed.TotalSeconds, 1), localMacs) with { Method = "NDIS capture (netsh trace)" };
                }
                catch (Exception ex) { notes.Add("NDIS packet trace could not be read: " + ex.Message); }
            if (dpc is not null) notes.AddRange(dpc.Notes);
            if (keepRawIn is not null)
                foreach (var f in new[] { etl, pktEtl, pcap, ndisEtl }.Where(File.Exists))
                    File.Move(f, Path.Combine(keepRawIn, Path.GetFileName(f)), overwrite: true);
            if (stacks is not null) notes.AddRange(stacks.Notes);
            return new TraceDigest(window.TotalSeconds, dpc, packets, notes, stacks, systemThreads);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            notes.Add("trace capture failed: " + ex.Message);
            return new TraceDigest(window.TotalSeconds, null, null, notes);
        }
        finally
        {
            if (pktOn && !pktStopped) try { await Run("pktmon.exe", "stop", CancellationToken.None); } catch { }
            if (wprOn && !wprStopped) try { await Run("wpr.exe", "-cancel", CancellationToken.None); } catch { }
            if (ndisOn && !ndisStopped) try { await Run("netsh.exe", "trace stop", CancellationToken.None, timeoutMs: 600_000); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { File.Delete(LockPath); } catch { }
        }
    }

    // A hard-killed Tracewright can't run finally; the lock records that WPR/pktmon sessions are ours to stop next time.
    private static string LockPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Tracewright", "trace.lock");

    private static void WriteLock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);
        File.WriteAllText(LockPath, $"{Environment.ProcessId} {System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime():O}");
    }

    /// <summary>Stops sessions a killed Tracewright left behind: only when our lock file names a process that is gone
    /// (or was restarted with the same PID), so another tool's WPR/pktmon session is never touched.</summary>
    public static async Task<bool> CleanupOrphansAsync(CancellationToken ct)
    {
        try
        {
            if (!File.Exists(LockPath)) return false;
            var parts = (await File.ReadAllTextAsync(LockPath, ct)).Split(' ');
            var alive = int.TryParse(parts[0], out var pid) && IsSameProcess(pid, parts.ElementAtOrDefault(1));
            if (alive) return false;
            await Run("wpr.exe", "-cancel", ct, ok: [0, 1, unchecked((int)0xc5583001), unchecked((int)0xc5580012)]);
            var status = await Run("pktmon.exe", "status", ct, ok: [0, 1]);
            if (status.Contains("tracewright-", StringComparison.OrdinalIgnoreCase)) await Run("pktmon.exe", "stop", ct, ok: [0, 1]);
            var netsh = await Run("netsh.exe", "trace show status", ct, ok: [0, 1]);
            if (netsh.Contains("tracewright-", StringComparison.OrdinalIgnoreCase)) await Run("netsh.exe", "trace stop", ct, ok: [0, 1], timeoutMs: 600_000);
            foreach (var d in Directory.EnumerateDirectories(Path.GetTempPath(), "tracewright-*"))
                try { Directory.Delete(d, recursive: true); } catch { }
            File.Delete(LockPath);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    private static bool IsSameProcess(int pid, string? startUtc)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return startUtc is not null && p.StartTime.ToUniversalTime().ToString("O") == startUtc;
        }
        catch { return false; }
    }

    /// <summary>Plain-words notes for frames the packet digest could not attribute (VPN tunnels, raw IP, odd links).</summary>
    internal static IEnumerable<string> LinkNotes(PcapngStats st) =>
        st.SkippedByLinkType.GroupBy(kv => PcapngReader.LinkName(kv.Key))
            .Select(g => $"{g.Sum(kv => kv.Value):N0} packets on {g.Key} links were not attributed to a sender");

    private static async Task<string> Run(string exe, string args, CancellationToken ct, int[]? ok = null, int timeoutMs = 60_000)
    {
        var path = Path.Combine(Environment.SystemDirectory, exe);
        var (code, output) = await ProcessRunner.RunWithExitCodeAsync(path, args, ct, timeoutMs);
        if (!(ok ?? [0]).Contains(code))
            throw new InvalidOperationException($"{exe} {args.Split(' ')[0]} failed ({code}): {output.Trim().Split('\n').LastOrDefault()?.Trim()}");
        return output;
    }
}
