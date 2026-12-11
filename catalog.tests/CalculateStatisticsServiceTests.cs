using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Catalog;
using Microsoft.Extensions.Logging.Abstractions;
using NetBricks;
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

    [Theory]
    [InlineData("score", AggregateFunctions.Default, false, true)]
    [InlineData("score", AggregateFunctions.AverageByRef, false, true)]
    [InlineData("score", AggregateFunctions.Default, true, false)]
    [InlineData("cost", AggregateFunctions.Default, false, false)]
    [InlineData("count", AggregateFunctions.Default, false, false)]
    [InlineData("cost", AggregateFunctions.Average, false, true)]
    public async Task CalculateAsync_UsesResolvedFunctionsWithoutChangingDefinitions(
        string key,
        AggregateFunctions configuredFunction,
        bool noP,
        bool eligible)
    {
        var definitions = new Dictionary<string, MetricDefinition>
        {
            [key] = new() { Name = key, AggregateFunction = configuredFunction, Tags = noP ? ["no-p"] : [] },
        };
        var experiment = new Experiment
        {
            Name = "experiment",
            Hypothesis = "test",
            MetricDefinitions = definitions,
            Results =
            [
                Row("baseline", "q1", key, new Metric { Value = 1m }),
                Row("baseline", "q2", key, new Metric { Value = 2m }),
                Row("candidate", "q1", key, new Metric { Value = 3m }),
                Row("candidate", "q2", key, new Metric { Value = 4m }),
            ],
        };
        using var service = CreateService();

        var statistics = await service.CalculateAsync(experiment, "baseline", experiment, "candidate");

        Assert.NotNull(statistics?.Metrics);
        if (eligible)
        {
            var metric = Assert.Single(statistics.Metrics).Value;
            Assert.NotNull(metric.PValue);
            Assert.InRange(metric.PValue.Value, 0m, 1m);
            Assert.Equal(2m, metric.CILower);
            Assert.Equal(2m, metric.CIUpper);
        }
        else
        {
            Assert.Empty(statistics.Metrics);
        }
        Assert.Equal(configuredFunction, Assert.Single(definitions).Value.AggregateFunction);
    }

    [Fact]
    public async Task CalculateAsync_DoesNotTreatInferredClassificationsAsNumericAverages()
    {
        var experiment = new Experiment
        {
            Name = "experiment",
            Hypothesis = "test",
            MetricDefinitions = new() { ["accuracy"] = new() { Name = "accuracy" } },
            Results =
            [
                Row("baseline", "q1", "accuracy", new Metric { Classification = "t+" }),
                Row("baseline", "q2", "accuracy", new Metric { Classification = "f+" }),
                Row("candidate", "q1", "accuracy", new Metric { Classification = "t+" }),
                Row("candidate", "q2", "accuracy", new Metric { Classification = "t+" }),
            ],
        };
        using var service = CreateService();

        var statistics = await service.CalculateAsync(experiment, "baseline", experiment, "candidate");

        Assert.Empty(statistics!.Metrics!);
        Assert.Equal(AggregateFunctions.Default, experiment.MetricDefinitions["accuracy"].AggregateFunction);
    }

    [Theory]
    [InlineData("baseline")]
    [InlineData("candidate")]
    public async Task CalculateAsync_SkipsMetricsWithConflictingResolvedFunctions(string mixedSet)
    {
        var experiment = new Experiment
        {
            Name = "experiment",
            Hypothesis = "test",
            MetricDefinitions = new() { ["accuracy"] = new() { Name = "accuracy" } },
            Results =
            [
                Row("baseline", "q1", "accuracy", new Metric { Value = 0.5m }),
                Row("baseline", "q2", "accuracy", new Metric { Value = 0.6m }),
                Row("candidate", "q1", "accuracy", new Metric { Value = 0.7m }),
                Row("candidate", "q2", "accuracy", new Metric { Value = 0.8m }),
            ],
        };
        experiment.Results.Find(result => result.Set == mixedSet && result.Ref == "q1")!
            .Metrics!["accuracy"] = new Metric { Classification = "t+" };
        using var service = CreateService();

        var statistics = await service.CalculateAsync(experiment, "baseline", experiment, "candidate");

        Assert.Empty(statistics!.Metrics!);
        Assert.Equal(AggregateFunctions.Default, experiment.MetricDefinitions["accuracy"].AggregateFunction);
    }

    private static Result Row(string set, string reference, string key, Metric metric) => new()
    {
        Set = set,
        Ref = reference,
        Metrics = new() { [key] = metric },
    };

    private static CalculateStatisticsService CreateService() =>
        new(new TestConfigFactory(), null!, NullLogger<CalculateStatisticsService>.Instance);

    private sealed class TestConfigFactory : IConfigFactory<IConfig>
    {
        public Task<IConfig> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IConfig>(new Config
            {
                MIN_ITERATIONS_TO_CALC_PVALUES = 2,
                CALC_PVALUES_USING_X_SAMPLES = 32,
            });
    }
}
