using System.Globalization;
using Catalog;
using Xunit;

namespace Catalog.Tests;

public class CalculateStatisticsServiceTests
{
    [Theory]
    [InlineData("0.5032", 10000, 2484, 7515)]
    [InlineData("0.1645", 176000, 73524, 102475)]
    [InlineData("0.487", 618000, 158517, 459482)]
    [InlineData("0.95", 10000, 250, 9749)]
    [InlineData("0.95", 1, 0, 0)]
    [InlineData("0.5", 2, 0, 1)]
    [InlineData("0.5", 3, 0, 2)]
    [InlineData("0.0000000000000000000000000001", 2, 0, 1)]
    [InlineData("0.0000000000000000000000000001", 2000000000, 999999999, 1000000000)]
    [InlineData("0.9999999999999999999999999999", 10000, 0, 9999)]
    public void CalculateConfidenceIntervalIndices_TrimsEqualTailsAndKeepsOrderedBounds(
        string confidenceLevel,
        int sampleCount,
        int expectedLower,
        int expectedUpper)
    {
        var (lower, upper) = CalculateStatisticsService.CalculateConfidenceIntervalIndices(
            sampleCount, decimal.Parse(confidenceLevel, CultureInfo.InvariantCulture));

        Assert.Equal(expectedLower, lower);
        Assert.Equal(expectedUpper, upper);
        Assert.InRange(lower, 0, upper);
        Assert.InRange(upper, lower, sampleCount - 1);
        Assert.Equal(lower, sampleCount - 1 - upper);
    }
}
