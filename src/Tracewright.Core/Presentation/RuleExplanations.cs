namespace Tracewright.Core.Presentation;

public record Explanation(string Headline, string WhatItMeans, IReadOnlyList<string> WhatToDo);

/// <summary>Plain-language wording for end users. Keep one entry per shipped rule (a test enforces this).</summary>
public static class RuleExplanations
{
    private static readonly Dictionary<string, Explanation> Map = new(StringComparer.Ordinal)
    {
        ["NET-001"] = new(
            "Another device is flooding your network",
            "Your network adapter is receiving far more broadcast/multicast packets than a normal PC sees. Windows has to " +
            "inspect every one of them, which delays all other network traffic on this PC. The cause is usually another " +
            "device on the same network (a smart-home hub, printer, TV, or a network loop), not this PC.",
            [
                "Unplug or power off recently added network devices one at a time and run Tracewright again.",
                "If you manage the switch or router: enable IGMP snooping / multicast filtering, and check for network loops.",
                "Run a Standard diagnosis: it records a packet trace and names the device sending the flood.",
            ]),
        ["CPU-001"] = new(
            "A driver is keeping a CPU core busy with interrupts",
            "One CPU core is spending a large share of its time on hardware interrupts and deferred procedure calls (DPC/ISR). " +
            "That work runs ahead of everything else, so the mouse, audio and network can stutter.",
            [
                "Update network, storage, audio and chipset drivers from the PC or device maker.",
                "If this showed up together with a network flood, fix the flood first. It is usually the cause.",
                "Run a Standard diagnosis: it records a kernel trace and names the driver.",
            ]),
        ["NET-002"] = new(
            "A network add-on is slowing every packet down",
            "A firewall, VPN or security product hooks into Windows' network filtering (WFP) and inspects traffic. On this PC " +
            "that inspection is taking a large share of a CPU core inside network interrupts, which delays everything else.",
            [
                "Update the product named in the evidence; network slowdowns are often fixed in newer versions.",
                "Temporarily disable it (or its web/network protection feature) and run Tracewright again to confirm.",
                "If it is a VPN, disconnect and compare. Remove products you no longer use.",
            ]),
        ["NET-003"] = new(
            "A network filter driver is in the way of every packet",
            "A driver installed as an NDIS filter sits between Windows and your network adapter (VPNs, packet capture tools, " +
            "virtualization and security products do this). It is using a large share of a CPU core on every packet.",
            [
                "Update or remove the product that owns the filter named in the evidence.",
                "To test, untick the filter in the adapter's Properties (Network Connections) and run Tracewright again; tick it to undo.",
                "Capture tools (Npcap, Wireshark) and old VPN clients are common causes.",
            ]),
        ["NET-004"] = new(
            "All network work is landing on one CPU core",
            "Receive-side scaling (RSS) spreads incoming network work across CPU cores. It is off on this adapter, so one core " +
            "handles every packet while it is also the busiest core on the PC.",
            [
                "Turn RSS back on: Device Manager → network adapter → Advanced → Receive Side Scaling = Enabled (reversible).",
                "Or in an admin PowerShell: Enable-NetAdapterRss -Name \"<adapter>\" (undo: Disable-NetAdapterRss).",
                "Update the network adapter driver from the PC or adapter maker.",
            ]),
        ["NET-005"] = new(
            "Packets are being lost on the way",
            "This PC is re-sending a lot of network data, but nothing on the PC itself is overloaded. The loss is probably " +
            "on the network path: Wi-Fi signal, a cable, a switch port, or the internet connection.",
            [
                "Try a wired connection or move closer to the Wi-Fi access point.",
                "Swap the network cable or switch port.",
                "Restart the router; if it keeps happening, contact your internet provider.",
            ]),
        ["AI-001"] = new(
            "AI apps are competing for this PC's resources",
            "AI assistants, agents and local model servers were using a large share of the CPU, memory or GPU/NPU during " +
            "the test. That leaves less for everything else and can make the PC, and its network handling, feel slow.",
            [
                "Close or pause the AI apps listed in the evidence if you're not using them right now.",
                "Local model servers (Ollama, LM Studio) keep models loaded in memory: set them to unload when idle, or use a smaller model.",
                "Open the AI workloads page to see each app's CPU, memory and GPU/NPU use, and why it counts as AI.",
            ]),
        ["IDLE-001"] = new(
            "A program is keeping the CPU busy while the PC is idle",
            "With nothing open, a Windows PC normally uses a few percent of its CPU. One program or service kept working through " +
            "the whole check. That keeps the fan running, drains the battery and leaves less CPU for what you start next.",
            [
                "If you recognise the program and don't need it running, close it or turn off its start-up entry (Task Manager > Startup apps).",
                "If you don't recognise it, look up its name and maker before removing anything. If it came from your IT department, tell them.",
                "Run the check again later: some background work stops on its own.",
            ]),
        ["IDLE-002"] = new(
            "A driver is keeping the CPU busy inside Windows",
            "The time is being spent in the Windows kernel (the \"System\" process in Task Manager). That is driver code working " +
            "in the background: storage, file system filters, security products or device drivers.",
            [
                "Run the Standard check: its kernel trace names the driver doing the work.",
                "Update or remove the product that installed that driver; keep chipset and storage drivers current.",
                "If it started after installing something (backup, antivirus, VPN, device software), uninstall that and compare.",
            ]),
        ["RDP-001"] = new(
            "The connection can't keep up with your remote session",
            "Windows 365, Azure Virtual Desktop and Remote Desktop send your screen as video. When the connection can't carry " +
            "enough of it, the remote PC lowers the picture quality (blurry, blocky text) and skips frames (jerky scrolling, slow " +
            "screen updates). Usually that is the network; a device you connect from that is too slow to keep up looks the same " +
            "from inside the session.",
            [
                "Use a wired connection or move closer to the Wi-Fi access point; pause big downloads, uploads and video calls on the same network.",
                "If you connect through a VPN, ask IT whether the remote desktop traffic can bypass it (split tunnel).",
                "Run the check again on another network (for example a phone hotspot), then from another device: whichever change fixes it is the culprit.",
            ]),
        ["RDP-002"] = new(
            "Your remote session is using TCP instead of UDP",
            "Remote desktop works best over UDP (RDP Shortpath). Over TCP only, a little delay or packet loss slows the whole " +
            "picture down. Usually a firewall, VPN or proxy is blocking UDP.",
            [
                "Ask IT to allow UDP for Windows 365 / Azure Virtual Desktop (RDP Shortpath, including TURN on UDP 3478).",
                "Turn the VPN off or split-tunnel the remote desktop traffic, then run the check again.",
                "In the Windows App, Connection information shows whether UDP is in use.",
            ]),
        ["RDP-003"] = new(
            "The remote PC is too busy",
            "The PC you connect to (the Cloud PC or session host) is short of CPU, so it can't encode the screen fast enough " +
            "or answer your clicks on time. Better network won't help.",
            [
                "Close programs inside the remote PC you are not using; the busiest one is named in the evidence.",
                "If it is always busy, ask IT for a bigger Cloud PC size or fewer users on the session host.",
                "Run the check again after closing it to confirm.",
            ]),
        ["RDP-004"] = new(
            "The device you connect from can't keep up",
            "Your own PC, thin client or browser can't draw the frames as fast as the remote PC sends them. Many or very " +
            "high-resolution monitors make this worse.",
            [
                "Update the Windows App / Remote Desktop client and the graphics driver on the device you connect from.",
                "Try fewer monitors or a lower resolution, or connect from a more powerful device to compare.",
                "Close heavy apps on the device you connect from.",
            ]),
        ["RDP-005"] = new(
            "The remote PC is far away on the network",
            "Every click and keystroke travels to the remote PC and back before you see a reaction. Above about 150 ms that " +
            "feels sluggish.",
            [
                "Use a wired connection and avoid VPNs that route traffic far away.",
                "Ask IT whether your Cloud PC is in the Azure region closest to you.",
            ]),
    };

    /// <summary>Finding-specific wording: when the trace named the sender or the driver, say so in plain words. With the run's
    /// process list, a catalogued background process (Defender, Windows Update, Search...) gets its own advice.</summary>
    public static Explanation For(Model.Finding f, Collectors.ProcessCpuSnapshot? processes = null)
    {
        var x = For(f.RuleId);
        if (f.RuleId == "NET-001" && System.Text.RegularExpressions.Regex.Match(f.Title, @" from (?<src>\S+) \((?<p>[^)]+)\)$") is { Success: true } m)
        {
            var src = m.Groups["src"].Value;
            return x with
            {
                Headline = $"{src} is flooding your network with {m.Groups["p"].Value} traffic",
                WhatToDo =
                [
                    $"Find {src} in your router's list of connected devices (or run 'arp -a' here to get its MAC address).",
                    "Restart, update or unplug that device, then run Tracewright again.",
                    "If you manage the switch or router: enable IGMP snooping / multicast filtering, and check for network loops.",
                ],
            };
        }
        if (f is { RuleId: "IDLE-001", Subject: { } proc })
        {
            var known = System.Text.RegularExpressions.Regex.Match(f.Title, @"^(?<what>[^:]+): ");
            var temporary = f.Title.EndsWith("usually temporary", StringComparison.Ordinal);
            var p = processes?.Top.FirstOrDefault(t => t.Name.Equals(proc, StringComparison.OrdinalIgnoreCase));
            return x with
            {
                Headline = known.Success ? $"{known.Groups["what"].Value} is keeping the CPU busy" : $"{proc} is keeping the CPU busy while the PC is idle",
                WhatItMeans = (p?.Kind ?? (temporary ? "maintenance" : null)) switch
                {
                    "maintenance" => "This is Windows housekeeping. It uses CPU for a while and then stops on its own, usually within the hour.",
                    "security" => "Your antivirus or security sensor is working in the background. That is normal during a scan, but it " +
                                  "should not stay this busy all the time.",
                    "sync" => "Files are being synced to the cloud. It uses CPU until the sync is done.",
                    "memory" => "Windows is squeezing memory to make room because RAM is nearly full. That costs CPU and makes everything slower.",
                    _ => x.WhatItMeans,
                },
                WhatToDo = p?.Advice is { Length: > 0 } advice
                    ? [advice, "Run the check again afterwards to confirm the CPU has settled."]
                    : x.WhatToDo,
            };
        }
        if (f is { RuleId: "IDLE-002", Subject: { } drv })
            return x with { Headline = $"The driver {drv} is keeping the CPU busy inside Windows" };
        if (f is { RuleId: "NET-002", Subject: { } addOn })
            return x with { Headline = $"The network add-on {addOn} is slowing every packet down" };
        if (f is { RuleId: "NET-003", Subject: { } filter })
            return x with { Headline = $"The network filter {filter} is in the way of every packet" };
        if (f.RuleId == "CPU-001")
        {
            if (System.Text.RegularExpressions.Regex.Match(f.Title, @" by (?<m>\S+)$") is { Success: true } d)
                return x with
                {
                    Headline = $"{d.Groups["m"].Value} is keeping a CPU core busy with interrupts",
                    WhatToDo =
                    [
                        $"Update {d.Groups["m"].Value} (see Drivers & filters for who made it), or roll back if the problem started after an update.",
                        "If this showed up together with a network flood, fix the flood first. It is usually the cause.",
                    ],
                };
            if (f.Title.Contains("Windows network/driver dispatch", StringComparison.Ordinal))
                return x with
                {
                    WhatToDo =
                    [
                        "If this showed up together with a network flood, fix the flood first. It is usually the cause.",
                        "Update network, storage and chipset drivers from the PC or device maker.",
                        "The time was spent inside Windows' own driver dispatch; naming the driver underneath needs stack traces (coming next).",
                    ],
                };
        }
        return x;
    }

    public static Explanation For(string ruleId) => Map.TryGetValue(ruleId, out var e) ? e :
        new($"Rule {ruleId} reported a problem", "See the evidence below.", ["Share the report with your IT contact."]);
}
