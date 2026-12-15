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
                "A future version will name the device sending the flood (kernel trace, milestone M2).",
            ]),
        ["CPU-001"] = new(
            "A driver is keeping a CPU core busy with interrupts",
            "One CPU core is spending a large share of its time on hardware interrupts and deferred procedure calls (DPC/ISR). " +
            "That work runs ahead of everything else, so the mouse, audio and network can stutter.",
            [
                "Update network, storage, audio and chipset drivers from the PC or device maker.",
                "If this showed up together with a network flood, fix the flood first. It is usually the cause.",
                "A future version will name the exact driver (kernel trace, milestone M2).",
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

    public static Explanation For(string ruleId) => Map.TryGetValue(ruleId, out var e) ? e :
        new($"Rule {ruleId} reported a problem", "See the evidence below.", ["Share the report with your IT contact."]);
}
