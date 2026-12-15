namespace Tracewright.Core.Playbooks;

public record Playbook(string Id, string Title, IReadOnlyDictionary<string, TimeSpan> Durations,
    IReadOnlyList<CounterSpec> Counters, IReadOnlyList<string> Rules, string ContentHash, string Summary = "");

public record CounterSpec(string Path, string PerInstance);
