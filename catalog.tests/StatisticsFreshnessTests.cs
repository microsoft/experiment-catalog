using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Catalog;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Catalog.Tests;

public class StatisticsFreshnessTests
{
    [Theory]
    [InlineData("aggregate")]
    [InlineData("no-p")]
    [InlineData("new-definition")]
    [InlineData("newly-eligible")]
    [InlineData("remove-no-p")]
    [InlineData("rename")]
    [InlineData("min-iterations")]
    [InlineData("legacy")]
    public async Task CompareAsync_StaleStatisticsAreNotDisplayed(string change)
    {
        var fixture = await CreateFixtureAsync(change);
        ApplyChange(fixture, change);

        var comparison = await fixture.Reader.CompareAsync("current", "experiment");

        foreach (var metric in comparison.Sets!.Single(x => x.Set == "candidate").Result!.Metrics!.Values)
        {
            Assert.Null(metric.PValue);
            Assert.Null(metric.CILower);
            Assert.Null(metric.CIUpper);
        }
    }

    [Theory]
    [InlineData("aggregate")]
    [InlineData("no-p")]
    [InlineData("new-definition")]
    [InlineData("newly-eligible")]
    [InlineData("remove-no-p")]
    [InlineData("rename")]
    [InlineData("min-iterations")]
    [InlineData("legacy")]
    public async Task QueuedRequest_RecalculatesStaleStatistics(string change)
    {
        var fixture = await CreateFixtureAsync(change);
        ApplyChange(fixture, change);

        await ProcessRequestAsync(fixture.Calculator);

        var statistics = Assert.Single(fixture.Storage.WrittenStatistics);
        if (change is "aggregate" or "no-p" or "min-iterations")
        {
            Assert.DoesNotContain("score", statistics.Metrics!.Keys);
        }
        else
        {
            Assert.NotNull(statistics.Metrics!["score"].PValue);
        }
        if (change is "new-definition" or "newly-eligible" or "remove-no-p" or "rename")
        {
            Assert.NotNull(statistics.Metrics!["other"].PValue);
        }
        Assert.Equal(fixture.Config.MIN_ITERATIONS_TO_CALC_PVALUES, statistics.MinIterations);
        if (change == "min-iterations")
        {
            Assert.Equal(fixture.Experiment.Statistics![0].MetricDefinitionsHash, statistics.MetricDefinitionsHash);
        }

        var comparison = await fixture.Reader.CompareAsync("current", "experiment");
        var metrics = comparison.Sets!.Single(x => x.Set == "candidate").Result!.Metrics!;
        foreach (var (name, metric) in statistics.Metrics!)
        {
            Assert.Equal(metric.PValue, metrics[name].PValue);
            Assert.Equal(metric.CILower, metrics[name].CILower);
            Assert.Equal(metric.CIUpper, metrics[name].CIUpper);
        }

        await ProcessRequestAsync(fixture.Calculator);
        Assert.Single(fixture.Storage.WrittenStatistics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Calculation_ReusesRawDefinitionFingerprintAcrossSets(bool periodicScan)
    {
        var fixture = await CreateFixtureAsync();
        fixture.Storage.Metrics.Single(x => x.Name == "score").AggregateFunction = AggregateFunctions.Default;
        fixture.Storage.Metrics.Remove(fixture.Storage.Metrics.Single(x => x.Name == "other"));
        fixture.Experiment.Results!.AddRange(
            fixture.Experiment.Results.Where(x => x.Set == "candidate")
                .Select(x => new Result { Set = "second-candidate", Ref = x.Ref, Metrics = x.Metrics }).ToList());
        fixture.Experiment.Modified = DateTimeOffset.UtcNow.AddMinutes(-20);

        await ProcessRequestAsync(fixture.Calculator, periodicScan);

        Assert.Equal(2, fixture.Storage.WrittenStatistics.Count);
        Assert.Single(fixture.Storage.WrittenStatistics.Select(x => x.MetricDefinitionsHash).Distinct());
        var comparison = await fixture.Reader.CompareAsync("current", "experiment");
        foreach (var set in comparison.Sets!.Where(x => x.Set != "baseline"))
        {
            Assert.NotNull(set.Result!.Metrics!["score"].PValue);
            Assert.NotNull(set.Result.Metrics["other"].PValue);
        }

        await ProcessRequestAsync(fixture.Calculator, periodicScan);
        Assert.Equal(2, fixture.Storage.WrittenStatistics.Count);
    }

    [Fact]
    public async Task UnchangedDefinitions_ReorderingAndDisplayEditsPreserveStatistics()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Storage.Metrics = fixture.Storage.Metrics.Reverse().ToList();
        var score = fixture.Storage.Metrics.Single(x => x.Name == "score");
        score.Description = "Updated description";
        score.Min = -10;
        score.Max = 20;
        score.IsImportant = true;
        score.Order = 99;
        score.Tags = ["lower-is-better", "display-only"];

        var comparison = await fixture.Reader.CompareAsync("current", "experiment");
        var metric = comparison.Sets!.Single(x => x.Set == "candidate").Result!.Metrics!["score"];
        var stored = fixture.Experiment.Statistics![0].Metrics!["score"];
        Assert.NotNull(stored.PValue);
        Assert.Equal(stored.PValue, metric.PValue);
        Assert.Equal(stored.CILower, metric.CILower);
        Assert.Equal(stored.CIUpper, metric.CIUpper);

        await ProcessRequestAsync(fixture.Calculator);
        Assert.Empty(fixture.Storage.WrittenStatistics);
    }

    [Fact]
    public async Task CalculateAsync_PersistsDefinitionHashAndSeparateMinimumIterations()
    {
        var fixture = await CreateFixtureAsync();
        var record = JObject.Parse(JsonConvert.SerializeObject(fixture.Experiment.Statistics![0]));

        Assert.Matches("^[0-9A-Fa-f]{64}$", record.Value<string>("metric_definitions_hash") ?? "");
        Assert.Equal(fixture.Config.MIN_ITERATIONS_TO_CALC_PVALUES, record.Value<int?>("min_iterations"));
    }

    private static async Task<Fixture> CreateFixtureAsync(string? change = null)
    {
        var config = new Config { MIN_ITERATIONS_TO_CALC_PVALUES = 1, CALC_PVALUES_USING_X_SAMPLES = 100 };
        var reader = ComparisonOverrideTests.CreateService(out var storage, config: config);
        if (change != "new-definition")
        {
            storage.Metrics.Add(new MetricDefinition
            {
                Name = "other",
                AggregateFunction = change == "remove-no-p" ? AggregateFunctions.Average : AggregateFunctions.Count,
                Tags = change == "remove-no-p" ? ["no-p"] : null,
            });
        }
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        experiment.Baseline = "baseline";
        foreach (var result in experiment.Results!)
        {
            result.Metrics!["other"] = new Metric { Value = result.Metrics["score"].Value * 2 };
        }
        experiment.MetricDefinitions = (await storage.GetMetricsAsync("current")).ToDictionary(x => x.Name);
        var calculator = new CalculateStatisticsService(
            new ComparisonOverrideTests.TestConfigFactory(config),
            storage,
            NullLogger<CalculateStatisticsService>.Instance);
        var statistics = await calculator.CalculateAsync(experiment, "baseline", experiment, "candidate");
        Assert.NotNull(statistics);
        Assert.NotNull(statistics.Metrics!["score"].PValue);
        experiment.Statistics = [JsonConvert.DeserializeObject<Statistics>(JsonConvert.SerializeObject(statistics))!];
        return new Fixture(reader, calculator, storage, experiment, config);
    }

    private static void ApplyChange(Fixture fixture, string change)
    {
        var score = fixture.Storage.Metrics.Single(x => x.Name == "score");
        switch (change)
        {
            case "aggregate":
                score.AggregateFunction = AggregateFunctions.Count;
                break;
            case "no-p":
                score.Tags = ["no-p"];
                break;
            case "new-definition":
                fixture.Storage.Metrics.Add(new MetricDefinition { Name = "other", AggregateFunction = AggregateFunctions.Average });
                break;
            case "newly-eligible":
                fixture.Storage.Metrics.Single(x => x.Name == "other").AggregateFunction = AggregateFunctions.Average;
                break;
            case "remove-no-p":
                fixture.Storage.Metrics.Single(x => x.Name == "other").Tags = [];
                break;
            case "rename":
                fixture.Storage.Metrics.Single(x => x.Name == "other").Name = "renamed";
                break;
            case "min-iterations":
                fixture.Config.MIN_ITERATIONS_TO_CALC_PVALUES = 5;
                break;
            case "legacy":
                var legacy = JObject.Parse(JsonConvert.SerializeObject(fixture.Experiment.Statistics![0]));
                legacy.Remove("metric_definitions_hash");
                legacy.Remove("min_iterations");
                fixture.Experiment.Statistics = [legacy.ToObject<Statistics>()!];
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }
    }

    private static Task ProcessRequestAsync(CalculateStatisticsService service, bool periodicScan = false)
    {
        var method = periodicScan ? "ProcessAllProjectsAsync" : "ProcessQueuedRequestAsync";
        object[] arguments = periodicScan
            ? [CancellationToken.None]
            : [new CalculateStatisticsRequest { Project = "current", Experiment = "experiment" }, CancellationToken.None];
        return (Task)typeof(CalculateStatisticsService)
            .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(service, arguments)!;
    }

    private sealed record Fixture(
        ExperimentService Reader,
        CalculateStatisticsService Calculator,
        ComparisonOverrideTests.TestStorage Storage,
        Experiment Experiment,
        Config Config);
}
