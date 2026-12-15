namespace Tracewright.Core.Rules;

public static class PerfMonInstanceName
{
    public static string Normalize(string description) => description
        .Replace('(', '[').Replace(')', ']').Replace('#', '_').Replace('/', '_').Replace('\\', '_');
}
