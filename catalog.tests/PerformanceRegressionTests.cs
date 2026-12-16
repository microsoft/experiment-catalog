using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Catalog;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetBricks;
using OpenTelemetry.Metrics;
using Xunit;

namespace Catalog.Tests;

public class PerformanceRegressionTests
{
    private const string ExperimentJsonl =
        "{\"name\":\"experiment\",\"hypothesis\":\"h\"}\n" +
        "{\"x\":\"R\",\"set\":\"s1\",\"ref\":\"q1\",\"created\":\"2026-01-01T00:00:00Z\",\"metrics\":{\"score\":{\"Value\":0.85}}}\n" +
        "{\"x\":\"R\",\"set\":\"s1\",\"ref\":\"q1\",\"created\":\"2026-01-01T00:00:05Z\",\"metrics\":{\"score\":{\"value\":0.95}}}\n";

    [Fact]
    public async Task StoragePreservesNewtonsoftFieldCompatibility()
    {
        using var store = CreateStore();
        using var storage = CreateStorage(store);

        var experiment = await storage.GetExperimentAsync("project", "experiment");

        Assert.Equal(0.85m, experiment.Results![0].Metrics!["score"].Value);
    }

    [Fact]
    public async Task ExperimentsAreNotRetainedAcrossRequests()
    {
        using var store = CreateStore();
        using var storage = CreateStorage(store);
        using (CatalogTelemetry.BeginRequestScope(new RequestTelemetryContext()))
        {
            var first = await storage.GetExperimentAsync("project", "experiment");
            first.Results![1].Metrics!["score"].Value = 0.1m;
        }
        using (CatalogTelemetry.BeginRequestScope(new RequestTelemetryContext()))
        {
            var second = await storage.GetExperimentAsync("project", "experiment");
            Assert.Equal(0.95m, second.Results![1].Metrics!["score"].Value);
        }
        Assert.Equal(2, store.Requests.Count(r => r.Method == "GET" && r.Name == "experiment.jsonl"));
    }

    [Fact]
    public async Task ContainerPropertiesAreReusedOnlyWithinARequest()
    {
        using var store = CreateStore();
        using var storage = CreateStorage(store);
        using (CatalogTelemetry.BeginRequestScope(new RequestTelemetryContext()))
        {
            await Task.WhenAll(
                storage.GetMetricsAsync("project"),
                storage.GetExperimentAsync("project", "experiment"));
            Assert.Single(store.Requests, r => r.Name.Length == 0 && r.Component is null);
        }
        using (CatalogTelemetry.BeginRequestScope(new RequestTelemetryContext()))
            await storage.GetMetricsAsync("project");

        Assert.Equal(2, store.Requests.Count(r => r.Name.Length == 0 && r.Component is null));
    }

    [Fact]
    public async Task ProjectWritesInvalidateRequestMetadata()
    {
        using var store = CreateStore();
        using var storage = CreateStorage(store);
        using var scope = CatalogTelemetry.BeginRequestScope(new RequestTelemetryContext());
        await storage.GetMetricsAsync("project");
        await storage.SetExperimentAsBaselineAsync("project", "experiment");
        var afterWrite = store.Requests.Count(r => r.Name.Length == 0 && r.Component is null);

        var baseline = await storage.GetProjectBaselineAsync("project");
        Assert.Equal("experiment", baseline.Name);
        Assert.Equal(afterWrite + 1, store.Requests.Count(r => r.Name.Length == 0 && r.Component is null));
    }

    [Fact]
    public async Task ConcurrentReadersShareOneContainerLookup()
    {
        using var store = CreateStore();
        using var storage = CreateStorage(store);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        store.BeforeRequest = async request =>
        {
            if (request.Name.Length != 0 || request.Component is not null) return;
            Interlocked.Increment(ref reads);
            entered.TrySetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        using var scope = CatalogTelemetry.BeginRequestScope(new RequestTelemetryContext());
        var metrics = storage.GetMetricsAsync("project");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var experiment = storage.GetExperimentAsync("project", "experiment");
        try
        {
            Assert.Equal(1, Volatile.Read(ref reads));
        }
        finally
        {
            resume.TrySetResult();
            await Task.WhenAll(metrics, experiment).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task FailedRequestLookupsCanBeRetried()
    {
        var context = new RequestTelemetryContext();
        var failure = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = context.GetOrAddAsync("test", () => failure.Task);
        failure.SetException(new InvalidOperationException("temporary"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);

        Assert.Equal(42, await context.GetOrAddAsync("test", () => Task.FromResult(42)));
    }

    [Fact]
    public async Task FailedStorageAttemptsAreMeasured()
    {
        using var store = CreateStore();
        store.BeforeRequest = _ => throw new HttpRequestException("transport unavailable");
        var options = new BlobClientOptions
        {
            Transport = new HttpClientTransport(new HttpClient(store, disposeHandler: false)),
            Retry = { MaxRetries = 0 },
        };
        options.AddPolicy(new StorageTelemetryPolicy(), Azure.Core.HttpPipelinePosition.PerRetry);
        var client = new BlobServiceClient(new Uri("http://127.0.0.1:10000/account"), options);
        var context = new RequestTelemetryContext();
        using var scope = CatalogTelemetry.BeginRequestScope(context);

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetBlobContainerClient("project").ExistsAsync());

        Assert.Equal(1, context.StorageRpcs);
    }

    [Fact]
    public async Task ComparisonAlwaysReturnsFullResults()
    {
        using var store = CreateStore();
        using var storage = CreateStorage(store);
        var config = new StaticConfigFactory();
        var service = new ExperimentService(NullLogger<ExperimentService>.Instance, storage, config,
            new DerivedMetricService(NullLogger<DerivedMetricService>.Instance, config));
        var controller = new ExperimentsController
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        controller.Request.Headers["X-Catalog-Fields"] = "compact";

        var response = await controller.CompareByRef(service, "project", "experiment", "s1", default);
        var comparison = Assert.IsType<ComparisonByRef>(Assert.IsType<OkObjectResult>(response.Result).Value);
        var result = comparison.ExperimentSet!.Results!["q1"];

        Assert.Equal("q1", result.Ref);
        Assert.Equal("s1", result.Set);
        Assert.Equal(5, result.Runtime);
        Assert.Equal(1, result.Metrics!["score"].UniqueRefs);
        Assert.Equal(AggregateFunctions.Average, result.Metrics["score"].AggregateFunction);
    }

    [Fact]
    public void ConfiguredTelemetrySubscribesToCatalogMetrics()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOpenTelemetry("catalog", "catalog-tests",
            "InstrumentationKey=00000000-0000-0000-0000-000000000001;IngestionEndpoint=http://127.0.0.1:9/");
        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetService<MeterProvider>());
        Assert.True(CatalogTelemetry.CacheHits.Enabled);
    }

    private static InMemoryBlobStorage CreateStore()
    {
        var store = new InMemoryBlobStorage();
        store.Seed("experiment.jsonl", ExperimentJsonl);
        store.Seed("metric_definitions.json",
            """[{"name":"score","min":0,"max":1,"aggregate_function":"Average"}]""");
        return store;
    }

    private static AzureBlobStorageService CreateStorage(InMemoryBlobStorage store)
    {
        var options = new BlobClientOptions
        {
            Transport = new HttpClientTransport(new HttpClient(store, disposeHandler: false)),
            Retry = { MaxRetries = 0 },
        };
        return BlobCompactionTests.CreateService(
            new BlobServiceClient(new Uri("http://127.0.0.1:10000/account"), options));
    }

    private sealed class StaticConfigFactory : IConfigFactory<IConfig>
    {
        public Task<IConfig> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IConfig>(new Config());
    }
}
