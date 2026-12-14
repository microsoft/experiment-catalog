using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Catalog;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Net.Http.Headers;
using NetBricks;
using Xunit;

namespace Catalog.Tests;

public class PerformanceOptimizationTests
{
    [Fact]
    public void ExperimentJsonlParser_ParsesHeaderResultsHiddenSetsAndStatistics()
    {
        var jsonl = string.Join('\n',
            """{"name":"exp-1","hypothesis":"faster parsing","created":"2026-01-02T03:04:05Z"}""",
            """{"x":"R","ref":"q1","set":"s1","created":"2026-01-02T04:00:00Z","metrics":{"acc":{"value":0.85},"cost":{"value":0.02}}}""",
            """{"x":"R","ref":"q2","set":"hidden-set","created":"2026-01-02T04:05:00Z","metrics":{"acc":{"value":0.5}}}""",
            """{"x":"X","set":"hidden-set"}""",
            """{"x":"P","set":"s1","baseline_set":"s0","baseline_result_count":3,"set_result_count":3,"num_samples":1000,"confidence_level":0.95,"metrics":{"acc":{"p_value":0.012,"ci_lower":0.01,"ci_upper":0.09}},"created":"2026-01-02T05:00:00Z"}""");
        var bytes = Encoding.UTF8.GetBytes(jsonl);

        var header = ExperimentJsonlParser.ParseHeaderOnly(bytes);
        Assert.Equal("exp-1", header.Name);
        Assert.Equal("faster parsing", header.Hypothesis);
        Assert.Null(header.Results);

        var full = ExperimentJsonlParser.ParseFull(bytes);
        Assert.Equal("exp-1", full.Name);
        Assert.Equal(2, full.Results!.Count);
        Assert.Equal(0.85m, full.Results[0].Metrics!["acc"].Value);
        Assert.Contains("hidden-set", full.HiddenSets);
        Assert.Equal(["s1"], full.Sets);
        var stat = Assert.Single(full.Statistics!);
        Assert.Equal("s1", stat.Set);
        Assert.Equal("s0", stat.BaselineSet);
        Assert.Equal(0.012m, stat.Metrics!["acc"].PValue);
    }

    [Fact]
    public void ExperimentJsonlParser_RejectsMalformedHiddenSetRecord()
    {
        var missingSet = Encoding.UTF8.GetBytes(
            """{"name":"exp-1","hypothesis":"h"}""" + "\n" + """{"x":"X"}""");
        var emptySet = Encoding.UTF8.GetBytes(
            """{"name":"exp-1","hypothesis":"h"}""" + "\n" + """{"x":"X","set":""}""");

        Assert.Throws<Newtonsoft.Json.JsonSerializationException>(() => ExperimentJsonlParser.ParseFull(missingSet));
        Assert.Throws<FormatException>(() => ExperimentJsonlParser.ParseFull(emptySet));
    }

    [Fact]
    public void AggregateSet_IsDeterministicAcrossCalls_AndReadOnlyIterationDoesNotMutate()
    {
        var created = new DateTime(2026, 2, 3, 12, 0, 0, DateTimeKind.Utc);
        var rawMetric = new Metric { Value = 0.75m };
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "deterministic",
            MetricDefinitions = new Dictionary<string, MetricDefinition>
            {
                ["score"] = new MetricDefinition
                {
                    Name = "score",
                    Min = 0m,
                    Max = 1m,
                    AggregateFunction = AggregateFunctions.Average,
                },
            },
            Results =
            [
                new Result
                {
                    Ref = "q1",
                    Set = "s1",
                    Created = created,
                    Metrics = new() { ["score"] = rawMetric },
                },
            ],
        };

        var agg1 = experiment.AggregateSet("s1")!;
        var agg2 = experiment.AggregateSet("s1")!;
        Assert.Equal(created, agg1.Created);
        Assert.Equal(agg1.Created, agg2.Created);

        var readOnly = Assert.Single(experiment.AggregateSetByEachResultReadOnly("s1")!);
        Assert.NotSame(rawMetric, readOnly.Metrics!["score"]);
        Assert.Null(rawMetric.AggregateFunction);
        Assert.Equal(AggregateFunctions.Average, readOnly.Metrics["score"].AggregateFunction);
    }

    [Fact]
    public void ComparisonByRef_ToCompact_StripsRedundantFieldsWithoutMutatingSource()
    {
        var originalMetric = new Metric
        {
            AggregateFunction = AggregateFunctions.Average,
            Count = 3,
            UniqueRefs = 1,
            Value = 0.8m,
            Normalized = 0.8m,
            StdDev = 0.04m,
            CoefficientOfVariation = 0.05m,
            Range = 0.1m,
            RangeMin = 0.75m,
            RangeMax = 0.85m,
            PValue = 0.02m,
            Wins = 2,
        };
        var source = new ComparisonByRef
        {
            MetricDefinitions = new Dictionary<string, MetricDefinition>
            {
                ["acc"] = new MetricDefinition
                {
                    Name = "acc",
                    Min = 0m,
                    Max = 1m,
                    AggregateFunction = AggregateFunctions.Average,
                },
            },
            ExperimentSet = new ComparisonByRefEntity
            {
                Project = "p",
                Experiment = "e",
                Set = "s1",
                Results = new Dictionary<string, Result>
                {
                    ["q1"] = new Result
                    {
                        Ref = "q1",
                        Set = "s1",
                        Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                        Runtime = 12,
                        Metrics = new() { ["acc"] = originalMetric },
                    },
                },
            },
        };

        var compact = source.ToCompact();
        var compactResult = compact.ExperimentSet!.Results!["q1"];
        var compactMetric = compactResult.Metrics!["acc"];

        Assert.Null(compactResult.Ref);
        Assert.Null(compactResult.Set);
        Assert.Null(compactMetric.AggregateFunction);
        Assert.Null(compactMetric.UniqueRefs);
        Assert.Null(compactMetric.Normalized);
        Assert.Null(compactMetric.CoefficientOfVariation);
        Assert.Null(compactMetric.Range);
        Assert.Equal(0.8m, compactMetric.Value);
        Assert.Equal(0.04m, compactMetric.StdDev);
        Assert.Equal(0.75m, compactMetric.RangeMin);
        Assert.Equal(0.85m, compactMetric.RangeMax);
        Assert.Equal(0.02m, compactMetric.PValue);
        Assert.Equal(2, compactMetric.Wins);

        // Source remains untouched
        Assert.Equal("q1", source.ExperimentSet.Results["q1"].Ref);
        Assert.Equal(0.8m, originalMetric.Normalized);
        Assert.Equal(0.05m, originalMetric.CoefficientOfVariation);
    }

    [Fact]
    public async Task HttpCachingMiddleware_EmitsETag_CompressesWithBrotli_AndReturns304OnMatch()
    {
        var payload = Encoding.UTF8.GetBytes("{\"data\":\"" + new string('a', 600) + "\"}");
        var middleware = new HttpCachingMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.Body.WriteAsync(payload);
        });

        // First request: receives ETag + Brotli-compressed body
        var ctx1 = new DefaultHttpContext();
        ctx1.Request.Method = HttpMethods.Get;
        ctx1.Request.Path = "/api/projects/p/experiments";
        ctx1.Request.Headers[HeaderNames.AcceptEncoding] = "br, gzip";
        using var body1 = new MemoryStream();
        ctx1.Response.Body = body1;

        await middleware.InvokeAsync(ctx1);

        Assert.Equal(StatusCodes.Status200OK, ctx1.Response.StatusCode);
        Assert.Equal("no-cache", ctx1.Response.Headers[HeaderNames.CacheControl].ToString());
        Assert.Equal("br", ctx1.Response.Headers[HeaderNames.ContentEncoding].ToString());
        Assert.Contains("Accept-Encoding", ctx1.Response.Headers[HeaderNames.Vary].ToString());
        var etag = ctx1.Response.Headers[HeaderNames.ETag].ToString();
        Assert.StartsWith("W/\"", etag);
        Assert.True(body1.Length < payload.Length);

        body1.Position = 0;
        using var brotli = new BrotliStream(body1, CompressionMode.Decompress);
        using var decompressed = new MemoryStream();
        await brotli.CopyToAsync(decompressed);
        Assert.Equal(payload, decompressed.ToArray());

        // Second request with matching If-None-Match: returns 304 with empty body
        var ctx2 = new DefaultHttpContext();
        ctx2.Request.Method = HttpMethods.Get;
        ctx2.Request.Path = "/api/projects/p/experiments";
        ctx2.Request.Headers[HeaderNames.IfNoneMatch] = etag;
        ctx2.Request.Headers[HeaderNames.AcceptEncoding] = "br, gzip";
        using var body2 = new MemoryStream();
        ctx2.Response.Body = body2;

        await middleware.InvokeAsync(ctx2);

        Assert.Equal(StatusCodes.Status304NotModified, ctx2.Response.StatusCode);
        Assert.Equal(0, body2.Length);
    }

    [Fact]
    public async Task HttpCachingMiddleware_SkipsPostAndNonApiRequests()
    {
        var payload = Encoding.UTF8.GetBytes("{\"ok\":true}");
        var middleware = new HttpCachingMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.Body.WriteAsync(payload);
        });

        var postCtx = new DefaultHttpContext();
        postCtx.Request.Method = HttpMethods.Post;
        postCtx.Request.Path = "/api/analysis/meaningful-tags";
        using var postBody = new MemoryStream();
        postCtx.Response.Body = postBody;

        await middleware.InvokeAsync(postCtx);
        Assert.Empty(postCtx.Response.Headers[HeaderNames.ETag].ToString());
        Assert.Equal(payload, postBody.ToArray());
    }

    [Fact]
    public async Task ExperimentService_GetNamedSetForChartAsync_ReturnsCompactChartProjection()
    {
        var storage = new StubChartStorageService(new Experiment
        {
            Name = "exp",
            Hypothesis = "h",
            Results =
            [
                new Result
                {
                    Ref = "q1",
                    Set = "s1",
                    GroundTruthUri = "https://example.com/gt",
                    InferenceUri = "https://example.com/inf",
                    Metrics = new()
                    {
                        ["acc"] = new Metric { Value = 0.9m },
                    },
                },
                new Result
                {
                    Ref = "q2",
                    Set = "s2",
                    Metrics = new() { ["acc"] = new Metric { Value = 0.4m } },
                },
            ],
        });

        var configFactory = new StaticConfigFactory(new Config());
        var service = new ExperimentService(
            NullLogger<ExperimentService>.Instance,
            storage,
            configFactory,
            new DerivedMetricService(NullLogger<DerivedMetricService>.Instance, configFactory));

        var chartResults = await service.GetNamedSetForChartAsync("p", "exp", "s1");
        var single = Assert.Single(chartResults);
        Assert.Equal("q1", single.Ref);
        Assert.Equal(0.9m, single.Metrics!["acc"].Value);
    }

    private sealed class StaticConfigFactory(IConfig config) : IConfigFactory<IConfig>
    {
        public Task<IConfig> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(config);
    }

    private sealed class StubChartStorageService(Experiment experiment) : IStorageService
    {
        public bool TryValidProjectName(string? projectName, out string? errorMessage) { errorMessage = null; return true; }
        public bool TryValidExperimentName(string? experimentName, out string? errorMessage) { errorMessage = null; return true; }
        public Task<IList<Project>> GetProjectsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Project> GetProjectAsync(string projectName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task AddProjectAsync(Project project, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Project> SetProjectDisplayAsync(string projectName, ProjectDisplay display, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IList<string>> ListTagsAsync(string projectName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task AddTagAsync(string projectName, Tag tag, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IList<Tag>> GetTagsAsync(string projectName, IEnumerable<string> tags, CancellationToken cancellationToken = default) => Task.FromResult<IList<Tag>>([]);
        public Task AddMetricsAsync(string projectName, IList<MetricDefinition> metrics, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IList<MetricDefinition>> GetMetricsAsync(string projectName, CancellationToken cancellationToken = default) =>
            Task.FromResult<IList<MetricDefinition>>([new MetricDefinition { Name = "acc", Min = 0m, Max = 1m, AggregateFunction = AggregateFunctions.Average }]);
        public Task<IList<CustomLink>> GetLinksAsync(string projectName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SetLinksAsync(string projectName, IList<CustomLink> links, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IList<Experiment>> GetExperimentsAsync(string projectName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task AddExperimentAsync(string projectName, Experiment experiment, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Experiment> SetExperimentDisplayAsync(string projectName, string experimentName, CardDisplay display, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SetExperimentAsBaselineAsync(string projectName, string experimentName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SetBaselineForExperiment(string projectName, string experimentName, string setName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task AddResultAsync(string projectName, string experimentName, Result result, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task HideSetAsync(string projectName, string experimentName, string setName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task AddStatisticsAsync(string projectName, string experimentName, Statistics statistics, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Experiment> GetProjectBaselineAsync(string projectName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Experiment> GetExperimentAsync(string projectName, string experimentName, bool includeResults = true, CancellationToken cancellationToken = default) =>
            Task.FromResult(experiment.CloneShallow());
        public Task OptimizeExperimentAsync(string projectName, string experimentName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Stream> DownloadExperimentAsync(string projectName, string experimentName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
