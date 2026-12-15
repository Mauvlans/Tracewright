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
    };

    /// <summary>Finding-specific wording: when the trace named the sender or the driver, say so in plain words.</summary>
    public static Explanation For(Model.Finding f)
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
