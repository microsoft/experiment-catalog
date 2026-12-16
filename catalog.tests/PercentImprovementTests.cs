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

    [Fact]
    public void Evaluate_DecimalPercentChangeCanRoundATinyNonzeroChangeToZero()
    {
        var definition = new MetricDefinition
        {
            Name = "ndcg",
            Min = 0m,
            Max = 0.0000000000000000000000000001m,
        };
        var baselineValue = 2m;
        var candidateValue = 2.0000000000000000000000000001m;

        Assert.True(definition.TryNormalize(baselineValue, out var baselineNormalized));
        Assert.True(definition.TryNormalize(candidateValue, out var candidateNormalized));
        Assert.Equal(1m, candidateNormalized - baselineNormalized);
        Assert.Equal(
            0m,
            (candidateNormalized - baselineNormalized) / System.Math.Abs(baselineNormalized));

        var policy = new PercentImprovement();
        var candidate = CreateResult(candidateValue);
        policy.Evaluate(
            candidate,
            CreateResult(baselineValue),
            new Dictionary<string, MetricDefinition> { ["ndcg"] = definition });

        Assert.Equal(0, candidate.PolicyResults!["PercentImprovement"].Pass);
        Assert.Equal(1, candidate.PolicyResults!["PercentImprovement"].Fail);
    }

    [Fact]
    public void Evaluate_SkipsMetricsWithZeroNormalizedBaseline()
    {
        var policy = new PercentImprovement();
        var candidate = CreateResult(0.5m);
        var baseline = CreateResult(0m);
        var definitions = new Dictionary<string, MetricDefinition>
        {
            ["ndcg"] = new() { Name = "ndcg", Min = 0m, Max = 1m },
        };

        policy.Evaluate(candidate, baseline, definitions);

        var result = candidate.PolicyResults!["PercentImprovement"];
        Assert.Equal(0, result.Pass);
        Assert.Equal(0, result.Fail);
        Assert.Equal(0, policy.NumResultsThatPassed);
        Assert.Equal(0, policy.NumResultsThatFailed);
    }

    private static Result CreateResult(decimal value) => new()
    {
        Metrics = new Dictionary<string, Metric>
        {
            ["ndcg"] = new() { Value = value },
        },
    };
}
