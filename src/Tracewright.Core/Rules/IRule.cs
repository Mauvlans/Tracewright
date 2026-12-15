using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

public interface IRule
{
    string Id { get; }
    Finding? Evaluate(Evidence e, RuleThresholds t);
}
