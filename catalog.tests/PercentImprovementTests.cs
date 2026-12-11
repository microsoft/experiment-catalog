using System.Collections.Generic;
using Catalog;
using Xunit;

namespace Catalog.Tests;

public class PercentImprovementTests
{
    [Theory]
    [InlineData(0, 1, -1, -2, false)]
    [InlineData(0, 1, -0.5, -0.25, true)]
    [InlineData(0, 1, -0.5, 0.25, true)]
    [InlineData(1, 0, 1.5, 1.25, true)]
    [InlineData(1, 0, 1.5, 1.75, false)]
    [InlineData(0, 1, 0.5, 0.75, true)]
    [InlineData(0, 1, 0.5, 0.25, false)]
    public void Evaluate_PreservesNormalizedChangeDirection(
        double min,
        double max,
        double baselineValue,
        double candidateValue,
        bool expectedPass)
    {
        var policy = new PercentImprovement();
        var candidate = CreateResult((decimal)candidateValue);
        var baseline = CreateResult((decimal)baselineValue);
        var definitions = new Dictionary<string, MetricDefinition>
        {
            ["ndcg"] = new()
            {
                Name = "ndcg",
                Min = (decimal)min,
                Max = (decimal)max,
            },
        };

        policy.Evaluate(candidate, baseline, definitions);

        var result = candidate.PolicyResults!["PercentImprovement"];
        Assert.Equal(expectedPass ? 1 : 0, result.Pass);
        Assert.Equal(expectedPass ? 0 : 1, result.Fail);
        Assert.Equal(expectedPass, policy.IsPassed);
    }

    private static Result CreateResult(decimal value) => new()
    {
        Metrics = new Dictionary<string, Metric>
        {
            ["ndcg"] = new() { Value = value },
        },
    };
}
