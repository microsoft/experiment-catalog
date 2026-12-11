using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Catalog;
using Xunit;
using Xunit.Abstractions;

namespace Catalog.Tests;

public class BlobCompactionIntegrationTests(ITestOutputHelper output)
{
    [AzuriteFact]
    public async Task ReinitializingAnAppendBlobPreservesItsInfiniteLease()
    {
        var client = CreateClient();
        var container = client.GetBlobContainerClient("lease-test-" + Guid.NewGuid().ToString("N"));
        await container.CreateAsync();
        try
        {
            var source = container.GetAppendBlobClient("experiment.jsonl");
            await source.CreateAsync();
            await source.AppendBlockAsync(new MemoryStream(Encoding.UTF8.GetBytes("before")));
            var lease = source.GetBlobLeaseClient();
            await lease.AcquireAsync(BlobLeaseClient.InfiniteLeaseDuration);
            await source.CreateAsync(new AppendBlobCreateOptions
            {
                Conditions = new AppendBlobRequestConditions { LeaseId = lease.LeaseId },
            });
            Assert.Equal(LeaseStatus.Locked, (await source.GetPropertiesAsync()).Value.LeaseStatus);
            var rejected = await Assert.ThrowsAsync<RequestFailedException>(() =>
                source.AppendBlockAsync(new MemoryStream(Encoding.UTF8.GetBytes("unprotected"))));
            Assert.Equal(412, rejected.Status);
            await source.AppendBlockAsync(new MemoryStream(Encoding.UTF8.GetBytes("restored")),
                new AppendBlobAppendBlockOptions { Conditions = new AppendBlobRequestConditions { LeaseId = lease.LeaseId } });
            await lease.ReleaseAsync();
            Assert.Equal("restored", (await source.DownloadContentAsync()).Value.Content.ToString());
        }
        finally
        {
            await container.DeleteAsync();
        }
    }

    [AzuriteFact]
    public async Task ThirtyThousandConcurrentResultsCompactWithoutDataOrMetadataLoss()
    {
        var client = CreateClient();
        var project = "compaction-test-" + Guid.NewGuid().ToString("N");
        var container = client.GetBlobContainerClient(project);
        await container.CreateAsync();
        try
        {
            var service = BlobCompactionTests.CreateService(client);
            await service.AddExperimentAsync(project, new Experiment { Name = "experiment", Hypothesis = "30,000 records" });
            await Parallel.ForEachAsync(Enumerable.Range(0, 30_000),
                new ParallelOptions { MaxDegreeOfParallelism = 32 },
                async (index, token) => await service.AddResultAsync(project, "experiment",
                    new Result { Set = "set-a", Ref = index.ToString(), Metrics = new Dictionary<string, Metric> { ["score"] = new() { Value = 1 } } }, token));
            var source = container.GetAppendBlobClient("experiment.jsonl");
            await source.SetHttpHeadersAsync(new BlobHttpHeaders
            {
                ContentType = "application/x-ndjson",
                ContentLanguage = "en",
                ContentDisposition = "attachment",
                CacheControl = "no-cache",
            });
            await source.SetMetadataAsync(new Dictionary<string, string>
            {
                ["baseline"] = "set-a",
                ["other"] = "preserved",
                ["display_note_b64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("test note")),
            });
            var before = (await source.GetPropertiesAsync()).Value;
            var timer = Stopwatch.StartNew();
            var beforeContent = (await source.DownloadContentAsync()).Value.Content.ToArray();
            var beforeRead = timer.Elapsed;
            timer.Restart();
            await service.OptimizeExperimentAsync(project, "experiment");
            var compactionTime = timer.Elapsed;
            var after = (await source.GetPropertiesAsync()).Value;
            timer.Restart();
            var afterContent = (await source.DownloadContentAsync()).Value.Content.ToArray();
            var afterRead = timer.Elapsed;
            Assert.Equal(30_001, before.BlobCommittedBlockCount);
            Assert.True(after.BlobCommittedBlockCount < 10);
            Assert.Equal(beforeContent, afterContent);
            Assert.Equal(before.Metadata.OrderBy(pair => pair.Key), after.Metadata.OrderBy(pair => pair.Key));
            Assert.Equal(before.ContentType, after.ContentType);
            Assert.Equal(before.ContentLanguage, after.ContentLanguage);
            Assert.Equal(before.ContentDisposition, after.ContentDisposition);
            Assert.Equal(before.CacheControl, after.CacheControl);
            var experiment = await service.GetExperimentAsync(project, "experiment");
            Assert.Equal(30_000, experiment.Results!.Count);
            Assert.Equal(30_000, experiment.Results.Select(result => result.Ref).Distinct().Count());
            Assert.Equal("set-a", experiment.Baseline);
            await service.AddResultAsync(project, "experiment", new Result { Set = "set-a", Ref = "after" });
            Assert.Equal(30_001, (await service.GetExperimentAsync(project, "experiment")).Results!.Count);
            output.WriteLine($"blocks: {before.BlobCommittedBlockCount} -> {after.BlobCommittedBlockCount}; bytes: {after.ContentLength}; " +
                $"read before: {beforeRead.TotalMilliseconds:F1} ms; read after: {afterRead.TotalMilliseconds:F1} ms; " +
                $"compaction: {compactionTime.TotalMilliseconds:F1} ms (Azurite, not a production latency benchmark)");
        }
        finally
        {
            await container.DeleteAsync();
        }
    }

    [AzuriteFact]
    public async Task InterruptedOverwriteIsRecoveredByAnotherClient()
    {
        var client = CreateClient();
        var project = "recovery-test-" + Guid.NewGuid().ToString("N");
        var container = client.GetBlobContainerClient(project);
        await container.CreateAsync(metadata: new Dictionary<string, string> { ["exp_catalog_type"] = "project" });
        try
        {
            var service = BlobCompactionTests.CreateService(client);
            await service.AddExperimentAsync(project, new Experiment { Name = "experiment", Hypothesis = "recovery" });
            await service.AddResultAsync(project, "experiment", new Result { Set = "set-a", Ref = "before" });
            var source = container.GetAppendBlobClient("experiment.jsonl");
            var original = (await source.DownloadContentAsync()).Value.Content.ToArray();
            var policy = new FailAfterResetPolicy();
            var faultyService = BlobCompactionTests.CreateService(CreateClient(policy));
            await Assert.ThrowsAnyAsync<Exception>(() => faultyService.OptimizeExperimentAsync(project, "experiment"));
            Assert.True(policy.Injected);
            Assert.Equal(LeaseStatus.Locked, (await source.GetPropertiesAsync()).Value.LeaseStatus);
            Assert.Equal(409, (await Assert.ThrowsAsync<HttpException>(() =>
                service.AddResultAsync(project, "experiment", new Result { Set = "set-a", Ref = "during" }))).StatusCode);

            await BlobCompactionTests.CreateService(CreateClient()).RecoverCompactionsAsync();

            Assert.Equal(original, (await source.DownloadContentAsync()).Value.Content.ToArray());
            Assert.Equal(LeaseStatus.Unlocked, (await source.GetPropertiesAsync()).Value.LeaseStatus);
            await service.AddResultAsync(project, "experiment", new Result { Set = "set-a", Ref = "after" });
            Assert.Equal(2, (await service.GetExperimentAsync(project, "experiment")).Results!.Count);
        }
        finally
        {
            await container.DeleteAsync();
        }
    }

    [AzuriteFact]
    public async Task GlobalControlSerializesCompactionAcrossProjectContainers()
    {
        var client = CreateClient();
        var firstProject = "global-first-" + Guid.NewGuid().ToString("N");
        var secondProject = "global-second-" + Guid.NewGuid().ToString("N");
        var firstContainer = client.GetBlobContainerClient(firstProject);
        var secondContainer = client.GetBlobContainerClient(secondProject);
        await firstContainer.CreateAsync();
        await secondContainer.CreateAsync();
        var policy = new PauseBeforeResetPolicy();
        Task? optimization = null;
        try
        {
            var service = BlobCompactionTests.CreateService(client);
            await service.AddExperimentAsync(firstProject, new Experiment { Name = "experiment", Hypothesis = "first" });
            await service.AddExperimentAsync(secondProject, new Experiment { Name = "experiment", Hypothesis = "second" });
            optimization = BlobCompactionTests.CreateService(CreateClient(policy))
                .OptimizeExperimentAsync(firstProject, "experiment");
            await policy.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20));

            var error = await Assert.ThrowsAsync<HttpException>(() =>
                service.OptimizeExperimentAsync(secondProject, "experiment"));
            Assert.Equal(409, error.StatusCode);
            await service.AddResultAsync(secondProject, "experiment", new Result { Set = "set-a", Ref = "concurrent" });
            Assert.Equal(LeaseStatus.Unlocked,
                (await firstContainer.GetBlobClient(".compaction/experiment-compaction.json").GetPropertiesAsync()).Value.LeaseStatus);
            policy.Resume.TrySetResult();
            await optimization;
            await service.OptimizeExperimentAsync(secondProject, "experiment");
            Assert.Single((await service.GetExperimentAsync(secondProject, "experiment")).Results!);
        }
        finally
        {
            policy.Resume.TrySetResult();
            if (optimization is not null) await Record.ExceptionAsync(() => optimization);
            await firstContainer.DeleteAsync();
            await secondContainer.DeleteAsync();
        }
    }

    private static BlobServiceClient CreateClient(HttpPipelinePolicy? policy = null)
    {
        var options = new BlobClientOptions { Retry = { MaxRetries = 0 } };
        if (policy is not null) options.AddPolicy(policy, HttpPipelinePosition.PerCall);
        return new(
        new Uri(Environment.GetEnvironmentVariable("CATALOG_TEST_BLOB_ENDPOINT")!.TrimEnd('/') + "/catalogtest"),
        new StorageSharedKeyCredential("catalogtest", Convert.ToBase64String(Encoding.UTF8.GetBytes("catalog-test-key"))),
        options);
    }

    private sealed class FailAfterResetPolicy : HttpPipelinePolicy
    {
        public bool Injected { get; private set; }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            ProcessNext(message, pipeline);

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            await ProcessNextAsync(message, pipeline);
            var uri = message.Request.Uri.ToUri();
            if (!Injected && message.Request.Method == RequestMethod.Put &&
                uri.AbsolutePath.EndsWith("/experiment.jsonl", StringComparison.Ordinal) &&
                string.IsNullOrEmpty(uri.Query) && message.Response.Status == 201)
            {
                Injected = true;
                throw new IOException("injected termination after lease-preserving overwrite");
            }
        }
    }

    private sealed class PauseBeforeResetPolicy : HttpPipelinePolicy
    {
        internal TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int paused;

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            ProcessNext(message, pipeline);

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            var uri = message.Request.Uri.ToUri();
            if (message.Request.Method == RequestMethod.Put &&
                uri.AbsolutePath.EndsWith("/experiment.jsonl", StringComparison.Ordinal) &&
                string.IsNullOrEmpty(uri.Query) && Interlocked.Exchange(ref paused, 1) == 0)
            {
                Reached.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            await ProcessNextAsync(message, pipeline);
        }
    }

    private sealed class AzuriteFactAttribute : FactAttribute
    {
        public AzuriteFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CATALOG_TEST_BLOB_ENDPOINT")))
                Skip = "Set CATALOG_TEST_BLOB_ENDPOINT to an isolated Azurite endpoint with the documented public test account.";
        }
    }
}
