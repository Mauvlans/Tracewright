using Tracewright.Core.Collectors;

namespace Tracewright.Core.Tests;

public class SeriesAggregatorTests
{
    [Fact]
    public void Aggregate_P95_NearestRank()
    {
        var s = SeriesAggregator.Aggregate("n", "i", Enumerable.Range(1, 100).Select(v => (double)v).ToArray());
        Assert.Equal(95, s.P95);
        Assert.Equal(50.5, s.Avg);
        Assert.Equal(100, s.Max);
        Assert.Equal(100, s.Samples);
    }

    [Fact]
    public void Aggregate_SingleValue() => Assert.Equal(7, SeriesAggregator.Aggregate("n", "i", [7]).P95);

    [Fact]
    public void Aggregate_Empty_Throws() =>
        Assert.Throws<ArgumentException>(() => SeriesAggregator.Aggregate("n", "i", []));

    [Fact]
    public void Aggregate_IgnoresNonFinite()
    {
        var s = SeriesAggregator.Aggregate("n", "i", [1, double.NaN, 3]);
        Assert.Equal((2, 2), (s.Avg, s.Samples));
    }
}
