using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Catalog;
using Microsoft.Extensions.Logging.Abstractions;
using NetBricks;
using Newtonsoft.Json;
using Xunit;

namespace Catalog.Tests;

public class ComparisonOverrideTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Compare_RejectsConflictingAggregateFunctions(bool byRef, bool externalTarget)
    {
        var service = CreateService(out var storage);
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        experiment.Baseline = "baseline";
        foreach (var row in experiment.Results!)
        {
            row.Metrics!["accuracy"] = new Metric { Classification = "t+" };
        }
        var numericExperiment = externalTarget
            ? await storage.GetExperimentAsync("foreign", "other")
            : experiment;
        foreach (var row in numericExperiment.Results!.Where(row => externalTarget || row.Set == "baseline"))
        {
            row.Metrics!["accuracy"] = new Metric { Value = 0.8m };
        }
        var target = externalTarget ? new ComparisonTarget("foreign", "other", "reference") : null;

        var exception = await Assert.ThrowsAsync<HttpException>(async () =>
        {
            if (byRef)
                await service.CompareByRefAsync("current", "experiment", "candidate", target: target);
            else
                await service.CompareAsync("current", "experiment", target: target);
        });

        Assert.Equal(400, exception.StatusCode);
        Assert.Contains("accuracy", exception.Message);
        Assert.Contains("Average", exception.Message);
        Assert.Contains("Accuracy", exception.Message);
        Assert.Contains("current/experiment", exception.Message);
        Assert.Contains(externalTarget ? "foreign/other/reference" : "baseline", exception.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Compare_RejectsConflictingPerRefFunctionsButHonorsFilters(bool byRef, bool filtered)
    {
        var service = CreateService(out var storage);
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        foreach (var row in experiment.Results!)
        {
            row.Metrics!["accuracy"] = row.Ref == "a"
                ? new Metric { Classification = "t+" }
                : new Metric { Value = 0.8m };
        }

        async Task Compare()
        {
            if (byRef)
                await service.CompareByRefAsync("current", "experiment", "candidate", filtered ? "focus" : "");
            else
                await service.CompareAsync("current", "experiment", filtered ? "focus" : "");
        }

        if (filtered)
        {
            await Compare();
        }
        else
        {
            var exception = await Assert.ThrowsAsync<HttpException>(Compare);
            Assert.Contains("ref 'b'", exception.Message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compare_RejectsConflictingProjectBaseline(bool byRef)
    {
        var service = CreateService(out var storage);
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        foreach (var row in experiment.Results!)
        {
            row.Metrics!["accuracy"] = new Metric { Classification = "t+" };
        }
        storage.ProjectBaseline = new Experiment
        {
            Name = "project-baseline",
            Hypothesis = "test",
            Results =
            [
                new Result { Set = "reference", Ref = "a", Metrics = new() { ["accuracy"] = new() { Value = 0.8m } } },
            ],
        };

        var exception = await Assert.ThrowsAsync<HttpException>(async () =>
        {
            if (byRef)
                await service.CompareByRefAsync("current", "experiment", "candidate");
            else
                await service.CompareAsync("current", "experiment");
        });

        Assert.Equal(400, exception.StatusCode);
        Assert.Contains("project baseline current/project-baseline/reference", exception.Message);
        Assert.Contains("accuracy", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compare_ExplicitFunctionOverridesInference(bool byRef)
    {
        var service = CreateService(out var storage);
        storage.MetricDefinitions.Add(new MetricDefinition
        {
            Name = "accuracy",
            AggregateFunction = AggregateFunctions.Average,
        });
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        foreach (var row in experiment.Results!)
        {
            row.Metrics!["accuracy"] = row.Set == "candidate" && row.Ref == "b"
                ? new Metric { Classification = "t+" }
                : new Metric { Value = 0.8m };
        }

        if (byRef)
        {
            var comparison = await service.CompareByRefAsync("current", "experiment", "candidate");
            Assert.Equal(0.8m, comparison.ExperimentSet!.Results!["a"].Metrics!["accuracy"].Value);
        }
        else
        {
            var comparison = await service.CompareAsync("current", "experiment");
            Assert.All(comparison.Sets!, set => Assert.Equal(0.8m, set.Result!.Metrics!["accuracy"].Value));
        }
        Assert.Equal(AggregateFunctions.Average, storage.MetricDefinitions.Single(metric => metric.Name == "accuracy").AggregateFunction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compare_MatchingInferredFunctionsSucceedWithoutAddingDefinitions(bool byRef)
    {
        var service = CreateService(out var storage);
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        foreach (var row in experiment.Results!)
        {
            row.Metrics!["accuracy"] = new Metric { Classification = "t+" };
        }

        if (byRef)
        {
            var comparison = await service.CompareByRefAsync("current", "experiment", "candidate");
            Assert.Equal(1m, comparison.ExperimentSet!.Results!["a"].Metrics!["accuracy"].Value);
            Assert.False(comparison.MetricDefinitions!.ContainsKey("accuracy"));
        }
        else
        {
            var comparison = await service.CompareAsync("current", "experiment");
            Assert.All(comparison.Sets!, set => Assert.Equal(1m, set.Result!.Metrics!["accuracy"].Value));
            Assert.False(comparison.MetricDefinitions!.ContainsKey("accuracy"));
        }
    }

    [Fact]
    public async Task CompareAsync_OverrideUsesSelectedSetAndOmitsStoredStatistics()
    {
        var service = CreateService(out _);
        var defaultComparison = await service.CompareAsync("current", "experiment");
        Assert.Equal(0.01m, defaultComparison.Sets!.First(x => x.Set == "candidate").Result!.Metrics!["score"].PValue);
        Assert.Null(defaultComparison.ComparisonTarget);

        var overrideComparison = await service.CompareAsync(
            "current", "experiment", target: new ComparisonTarget("current", "other", "reference"));
        Assert.Equal("other", overrideComparison.ComparisonTarget!.Experiment);
        var candidateMetric = overrideComparison.Sets!.First(x => x.Set == "candidate").Result!.Metrics!["score"];
        Assert.Equal(4m, candidateMetric.Value);
        Assert.Null(candidateMetric.PValue);
        Assert.Equal(1, candidateMetric.Wins);
        Assert.Equal("baseline", overrideComparison.ExperimentBaseline!.Set);
    }

    [Fact]
    public async Task CompareAsync_CrossProjectIgnoresTagsOnTargetAndUsesCurrentDefinitions()
    {
        var service = CreateService(out var storage);
        var comparison = await service.CompareAsync(
            "current", "experiment", "focus", "",
            target: new ComparisonTarget("foreign", "other", "reference"));

        var candidateMetric = comparison.Sets!.First(x => x.Set == "candidate").Result!.Metrics!["score"];
        Assert.Equal(3m, candidateMetric.Value);
        Assert.Equal(6m, comparison.ComparisonTarget!.Result!.Metrics!["score"].Value);
        Assert.Equal(2, comparison.ComparisonTarget.Count);
        Assert.Equal(1, candidateMetric.Wins);
        Assert.Equal("current", Assert.Single(storage.MetricProjects));

        var sameProject = await service.CompareAsync(
            "current", "experiment", "focus", "",
            target: new ComparisonTarget("current", "other", "reference"));
        Assert.Equal(2m, sameProject.ComparisonTarget!.Result!.Metrics!["score"].Value);
    }

    [Fact]
    public async Task CompareByRefAsync_UsesSelectedTargetAndRejectsMissingSet()
    {
        var service = CreateService(out _);
        var comparison = await service.CompareByRefAsync(
            "current", "experiment", "candidate", target: new ComparisonTarget("foreign", "other", "reference"));
        Assert.Equal(2m, comparison.ComparisonTarget!.Results!["a"].Metrics!["score"].Value);
        Assert.Equal(10m, comparison.ComparisonTarget.Results["b"].Metrics!["score"].Value);
        Assert.Equal(1m, comparison.ExperimentBaseline!.Results!["a"].Metrics!["score"].Value);

        var filtered = await service.CompareByRefAsync(
            "current", "experiment", "candidate", "focus", "",
            target: new ComparisonTarget("current", "other", "reference"));
        var filteredTarget = Assert.IsType<ComparisonByRefEntity>(filtered.ComparisonTarget);
        Assert.Single(filteredTarget.Results!);
        Assert.Contains("a", filteredTarget.Results!.Keys);

        await Assert.ThrowsAsync<HttpException>(() => service.CompareAsync(
            "current", "experiment", target: new ComparisonTarget("foreign", "other", "missing")));
    }

    [Fact]
    public async Task MeaningfulTagsAsync_UsesUnfilteredCrossProjectTarget()
    {
        CreateService(out var storage);
        var analysisService = new AnalysisService(storage, new NoDerivedMetrics());
        var response = await analysisService.GetMeaningfulTagsAsync(new MeaningfulTagsRequest
        {
            Project = "current",
            Experiment = "experiment",
            Set = "candidate",
            Metric = "score",
            ComparisonTarget = new ComparisonTarget("foreign", "other", "reference"),
        });
        var tag = Assert.Single(response.Tags!);
        Assert.Equal(-3m, tag.Diff);
        Assert.Equal(-3m, tag.Impact);
    }

    [Fact]
    public async Task GetNamedSetAsync_UsesCurrentProjectDefinitionsForImportedIterations()
    {
        var service = CreateService(out var storage);
        var results = await service.GetNamedSetAsync(
            "foreign", "other", "reference", metricProject: "current");
        Assert.Equal(2, results.Count());
        Assert.Equal("current", Assert.Single(storage.MetricProjects));
    }

    [Fact]
    public async Task CompareAsync_RefFilterBoundsAllEntitiesBeforeTagUnion()
    {
        var service = CreateService(out var storage);
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        experiment.Baseline = "baseline";
        experiment.Results!.AddRange(
        [
            Row("partial", "a", 7),
            new Result { Set = "partial", Ref = "b", Metrics = new() { ["latency"] = new Metric { Value = 10 } } },
            new Result { Set = "partial", Ref = "c", Annotations = [new Annotation { Text = "unfinished" }] },
            new Result { Set = "partial", Metrics = new() { ["score"] = new Metric { Value = 100 } } },
            Row("partial", "a", 9),
        ]);

        var comparison = await service.CompareAsync(
            "current", "experiment", "focus,outside",
            target: new ComparisonTarget("foreign", "other", "reference"),
            refFilter: new RefFilter("partial", "score"));

        Assert.Equal("a", Assert.Single(comparison.RefFilterRefs!));
        Assert.Equal(1m, comparison.ProjectBaseline!.Result!.Metrics!["score"].Value);
        Assert.Equal(1m, comparison.ExperimentBaseline!.Result!.Metrics!["score"].Value);
        Assert.Equal(2m, comparison.ComparisonTarget!.Result!.Metrics!["score"].Value);
        var candidate = comparison.Sets!.First(x => x.Set == "candidate").Result!.Metrics!["score"];
        Assert.Equal(3m, candidate.Value);
        Assert.Equal(1, candidate.UniqueRefs);
        Assert.Equal(1, candidate.Wins);
        var partial = comparison.Sets!.First(x => x.Set == "partial").Result!;
        Assert.Equal(8m, partial.Metrics!["score"].Value);
        Assert.Equal(2, partial.Metrics["score"].Count);
        Assert.False(partial.Metrics.ContainsKey("latency"));
        Assert.Null(partial.Annotations);
    }

    [Fact]
    public async Task CompareAsync_RefFilterOmitsFullDatasetStatisticsAndCanBeRemoved()
    {
        var service = CreateService(out var storage);
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        experiment.Results!.Add(Row("partial", "a", 7));

        var filtered = await service.CompareAsync(
            "current", "experiment", refFilter: new RefFilter("partial", "score"));
        var metric = filtered.Sets!.First(x => x.Set == "candidate").Result!.Metrics!["score"];
        Assert.Equal(3m, metric.Value);
        Assert.Null(metric.PValue);
        Assert.Null(metric.CILower);
        Assert.Null(metric.CIUpper);

        var unfiltered = await service.CompareAsync("current", "experiment");
        Assert.Null(unfiltered.RefFilterRefs);
        Assert.Equal(4m, unfiltered.Sets!.First(x => x.Set == "candidate").Result!.Metrics!["score"].Value);
    }

    [Fact]
    public async Task CompareByRefAsync_RefFilterCannotBeExpandedByTagsOrTargets()
    {
        var service = CreateService(out var storage);
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        experiment.Results!.Add(Row("partial", "b", 7));
        var filter = new RefFilter("partial", "score");

        var comparison = await service.CompareByRefAsync(
            "current", "experiment", "candidate", "focus,outside",
            target: new ComparisonTarget("foreign", "other", "reference"), refFilter: filter);
        Assert.Equal("b", Assert.Single(comparison.ProjectBaseline!.Results!).Key);
        Assert.Equal("b", Assert.Single(comparison.ExperimentBaseline!.Results!).Key);
        Assert.Equal("b", Assert.Single(comparison.ComparisonTarget!.Results!).Key);
        Assert.Equal("b", Assert.Single(comparison.ExperimentSet!.Results!).Key);

        var excluded = await service.CompareByRefAsync(
            "current", "experiment", "candidate", excludeTagsStr: "outside", refFilter: filter);
        Assert.Empty(excluded.ExperimentSet!.Results!);
    }

    [Fact]
    public async Task CompareAsync_EmptyRefBoundaryDoesNotFallBackToUnfilteredResults()
    {
        var service = CreateService(out _);
        var filter = new RefFilter("candidate", "missing-metric");
        var comparison = await service.CompareAsync(
            "current", "experiment", "focus,outside", refFilter: filter);
        Assert.Empty(comparison.RefFilterRefs!);
        Assert.All(comparison.Sets!, entity => Assert.Empty(entity.Result!.Metrics!));
        Assert.Empty(comparison.ProjectBaseline!.Result!.Metrics!);

        var byRef = await service.CompareByRefAsync(
            "current", "experiment", "candidate", refFilter: filter);
        Assert.Empty(byRef.ExperimentSet!.Results!);
        await Assert.ThrowsAsync<HttpException>(() => service.CompareAsync(
            "current", "experiment", refFilter: new RefFilter("missing-set", "score")));
        await Assert.ThrowsAsync<HttpException>(() => service.CompareAsync(
            "current", "experiment", refFilter: new RefFilter("candidate", "")));
    }

    [Fact]
    public async Task CompareAsync_RefFilterSupportsRuntimeDerivedMetrics()
    {
        var service = CreateService(out var storage, new ScoreDerivedMetrics());
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        experiment.Results!.AddRange(
        [
            Row("partial", "a", 7),
            new Result { Set = "partial", Ref = "b", Metrics = new() { ["latency"] = new Metric { Value = 10 } } },
        ]);
        var comparison = await service.CompareAsync(
            "current", "experiment", refFilter: new RefFilter("partial", "derived-score"));
        Assert.Equal("a", Assert.Single(comparison.RefFilterRefs!));
        Assert.Equal(3m, comparison.Sets!.First(x => x.Set == "candidate").Result!.Metrics!["score"].Value);
    }

    [Theory]
    [InlineData("cat", "bear", "", "B,C")]
    [InlineData("cat", "", "", "B,C")]
    [InlineData("cat", "bird", "", "")]
    [InlineData("cat", "mouse", "", "B")]
    [InlineData("cat", "fish", "", "C")]
    [InlineData("cat", "bird,mouse", "", "B")]
    [InlineData("cat", "bear,fox", "", "B,C")]
    [InlineData("cat", "bear", "mouse", "C")]
    [InlineData("cat", "bear", "bear", "")]
    [InlineData("cat", "", "bird", "B,C")]
    [InlineData("cat", "", "fox", "B")]
    [InlineData("cat", "empty", "", "")]
    [InlineData("cat", "mouse", "mouse", "")]
    [InlineData("cat", "mouse,fox", "fish", "B")]
    [InlineData("cat", "bear", "mouse,fish", "")]
    [InlineData("dog", "bear", "", "A,B,C")]
    [InlineData(null, "bear", "", "A,B,C")]
    [InlineData(null, "bear", "mouse", "A,C")]
    public async Task Compare_CatAndDogRefBoundariesIntersectIncludeAndExcludeTags(
        string? filterSet,
        string includeTags,
        string excludeTags,
        string expectedRefs)
    {
        var service = CreateService(out var storage);
        var experiment = await storage.GetExperimentAsync("current", "experiment");
        experiment.Baseline = "dog";
        experiment.Results =
        [
            Row("cat", "B", 2), Row("cat", "C", 4),
            Row("dog", "A", 1), Row("dog", "B", 3), Row("dog", "C", 5),
        ];
        storage.TagRefs["bear"] = ["A", "B", "C"];
        storage.TagRefs["bird"] = ["A"];
        storage.TagRefs["mouse"] = ["B"];
        storage.TagRefs["fish"] = ["C"];
        storage.TagRefs["fox"] = ["C", "D"];
        storage.TagRefs["empty"] = [];
        var filter = filterSet is null ? null : new RefFilter(filterSet, "score");
        var expected = expectedRefs.Split(',', StringSplitOptions.RemoveEmptyEntries);

        var byRef = await service.CompareByRefAsync(
            "current", "experiment", "dog", includeTags, excludeTags, refFilter: filter);
        Assert.Equal(expected, byRef.ExperimentSet!.Results!.Keys.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(expected, byRef.ProjectBaseline!.Results!.Keys.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(expected, byRef.ExperimentBaseline!.Results!.Keys.OrderBy(x => x, StringComparer.Ordinal));

        var aggregate = await service.CompareAsync(
            "current", "experiment", includeTags, excludeTags, refFilter: filter);
        if (filterSet is null)
        {
            Assert.Null(aggregate.RefFilterRefs);
        }
        else
        {
            var boundary = filterSet == "cat" ? new[] { "B", "C" } : new[] { "A", "B", "C" };
            Assert.Equal(boundary, aggregate.RefFilterRefs!.OrderBy(x => x, StringComparer.Ordinal));
        }

        var dog = aggregate.Sets!.Single(x => x.Set == "dog");
        foreach (var entity in new[] { dog, aggregate.ProjectBaseline!, aggregate.ExperimentBaseline! })
        {
            if (expected.Length == 0)
            {
                Assert.Empty(entity.Result!.Metrics!);
                continue;
            }
            var metric = entity.Result!.Metrics!["score"];
            Assert.Equal(expected.Length, metric.Count);
            Assert.Equal(expected.Length, metric.UniqueRefs);
            var expectedValue = experiment.Results
                .Where(x => x.Set == "dog" && expected.Contains(x.Ref))
                .Average(x => x.Metrics!["score"].Value);
            Assert.Equal(expectedValue, metric.Value);
        }
    }

    [Fact]
    public void MeaningfulTagsRequest_DeserializesComparisonTarget()
    {
        var request = JsonConvert.DeserializeObject<MeaningfulTagsRequest>(
            """{"project":"current","experiment":"experiment","set":"candidate","metric":"score","comparison_target":{"project":"foreign","experiment":"other","set":"reference"}}""");
        Assert.Equal(new ComparisonTarget("foreign", "other", "reference"), request!.ComparisonTarget);
    }

    internal static ExperimentService CreateService(
        out TestStorage storage,
        IDerivedMetricService? derivedMetrics = null,
        Config? config = null)
    {
        var baseline = new Experiment
        {
            Name = "experiment",
            Hypothesis = "baseline",
            Results =
            [
                Row("baseline", "a", 1), Row("baseline", "b", 1),
                Row("candidate", "a", 3), Row("candidate", "b", 5),
            ],
            Statistics =
            [
                new Statistics
                {
                    BaselineExperiment = "experiment", BaselineSet = "baseline", Set = "candidate",
                    BaselineResultCount = 2, SetResultCount = 2, NumSamples = 10000, ConfidenceLevel = 0.95m,
                    Metrics = new() { ["score"] = new Metric { PValue = 0.01m } },
                },
            ],
        };
        var other = new Experiment
        {
            Name = "other",
            Hypothesis = "alternate",
            Results =
            [
                Row("reference", "a", 2), Row("reference", "b", 10),
            ],
        };
        storage = new TestStorage(baseline, other);
        baseline.Statistics![0].MetricDefinitionsHash = Statistics.GetMetricDefinitionsHash(storage.MetricDefinitions);
        baseline.Statistics[0].MinIterations = (config ?? new Config()).MIN_ITERATIONS_TO_CALC_PVALUES;
        return new ExperimentService(
            NullLogger<ExperimentService>.Instance,
            storage,
            new TestConfigFactory(config),
            derivedMetrics ?? new NoDerivedMetrics());
    }

    private static Result Row(string set, string reference, decimal value) => new()
    {
        Set = set,
        Ref = reference,
        Metrics = new() { ["score"] = new Metric { Value = value } },
    };

    internal sealed class TestConfigFactory(Config? config = null) : IConfigFactory<IConfig>
    {
        public Task<IConfig> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IConfig>(config ?? new Config());
    }

    private sealed class NoDerivedMetrics : IDerivedMetricService
    {
        public Task ApplyAsync(
            IReadOnlyCollection<DerivedMetricGroup> groups,
            IReadOnlyDictionary<string, MetricDefinition> definitions,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ScoreDerivedMetrics : IDerivedMetricService
    {
        public Task ApplyAsync(
            IReadOnlyCollection<DerivedMetricGroup> groups,
            IReadOnlyDictionary<string, MetricDefinition> definitions,
            CancellationToken cancellationToken = default)
        {
            foreach (var group in groups)
            {
                if (group.Target.Metrics?.TryGetValue("score", out var score) == true)
                {
                    group.Target.Metrics["derived-score"] = new Metric { Value = score.Value };
                }
            }
            return Task.CompletedTask;
        }
    }

    internal sealed class TestStorage(Experiment baseline, Experiment other) : IStorageService
    {
        public List<Statistics> WrittenStatistics { get; } = [];
        public Experiment? ProjectBaseline { get; set; }
        public List<MetricDefinition> MetricDefinitions { get; } =
            [new MetricDefinition { Name = "score", AggregateFunction = AggregateFunctions.Average, Min = 0, Max = 10 }];
        public List<string> MetricProjects { get; } = [];
        public Dictionary<string, List<string>> TagRefs { get; } = new()
        {
            ["focus"] = ["a"],
            ["outside"] = ["b"],
        };
        public Task<Experiment> GetExperimentAsync(string project, string experiment, bool includeResults = true, CancellationToken cancellationToken = default) =>
            Task.FromResult(experiment == "other" ? other : baseline);
        public Task<Experiment> GetProjectBaselineAsync(string project, CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectBaseline ?? baseline);
        public Task<IList<MetricDefinition>> GetMetricsAsync(string project, CancellationToken cancellationToken = default)
        {
            MetricProjects.Add(project);
            return Task.FromResult<IList<MetricDefinition>>(
                JsonConvert.DeserializeObject<List<MetricDefinition>>(JsonConvert.SerializeObject(MetricDefinitions))!);
        }
        public Task<IList<Tag>> GetTagsAsync(string project, IEnumerable<string> names, CancellationToken cancellationToken = default) =>
            Task.FromResult<IList<Tag>>(names.Select(name => new Tag { Name = name, Refs = TagRefs[name] }).ToList());
        public bool TryValidProjectName(string? name, out string? error) => throw new NotSupportedException();
        public bool TryValidExperimentName(string? name, out string? error) => throw new NotSupportedException();
        public Task<IList<Project>> GetProjectsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IList<Project>>([new Project { Name = "current" }]);
        public Task<Project> GetProjectAsync(string project, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddProjectAsync(Project project, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Project> SetProjectDisplayAsync(string project, ProjectDisplay display, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IList<string>> ListTagsAsync(string project, CancellationToken cancellationToken = default) =>
            Task.FromResult<IList<string>>(["focus"]);
        public Task AddTagAsync(string project, Tag tag, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddMetricsAsync(string project, IList<MetricDefinition> metrics, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IList<CustomLink>> GetLinksAsync(string project, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetLinksAsync(string project, IList<CustomLink> links, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IList<Experiment>> GetExperimentsAsync(string project, CancellationToken cancellationToken = default) =>
            Task.FromResult<IList<Experiment>>([baseline]);
        public Task AddExperimentAsync(string project, Experiment experiment, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Experiment> SetExperimentDisplayAsync(string project, string experiment, CardDisplay display, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetExperimentAsBaselineAsync(string project, string experiment, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetBaselineForExperiment(string project, string experiment, string set, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddResultAsync(string project, string experiment, Result result, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task HideSetAsync(string project, string experiment, string set, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddStatisticsAsync(string project, string experiment, Statistics statistics, CancellationToken cancellationToken = default)
        {
            WrittenStatistics.Add(statistics);
            (baseline.Statistics ??= []).Add(
                JsonConvert.DeserializeObject<Statistics>(JsonConvert.SerializeObject(statistics))!);
            return Task.CompletedTask;
        }
        public Task OptimizeExperimentAsync(string project, string experiment, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Stream> DownloadExperimentAsync(string project, string experiment, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
