using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.Storage.Blobs;
using Catalog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NetBricks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Catalog.Tests;

public class BlobCompactionTests
{
    private const string Header = "{\"name\":\"experiment\",\"hypothesis\":\"test\"}\n";
    private const string ResultRecord = "{\"x\":\"R\",\"set\":\"set-a\",\"ref\":\"original\",\"metrics\":{}}\n";
    private const string Original = Header + ResultRecord;

    [Fact]
    public async Task CompactionNeverDeletesCanonicalAndPreservesContentAndMetadata()
    {
        using var store = CreateStore();
        store.Blobs["experiment.jsonl"].Metadata["baseline"] = "set-a";
        await CreateService(store).OptimizeExperimentAsync("project", "experiment");

        Assert.Equal(Original, store.Text("experiment.jsonl"));
        Assert.Equal("set-a", store.Blobs["experiment.jsonl"].Metadata["baseline"]);
        Assert.Equal("application/x-ndjson", store.Blobs["experiment.jsonl"].ContentType);
        Assert.DoesNotContain(store.Requests, request => request.Name == "experiment.jsonl" && request.Method == "DELETE");
        Assert.Null(store.Blobs["experiment.jsonl"].Lease);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InFlightAppendIsEitherPreservedOrRejectedAsRetryableConflict(bool afterReset)
    {
        using var store = CreateStore();
        var appendReached = Signal();
        var resumeAppend = Signal();
        var rewriteReached = Signal();
        var resumeRewrite = Signal();
        var pausedAppend = false;
        var pausedRewrite = false;
        store.BeforeRequest = async request =>
        {
            if (request.Name != "experiment.jsonl") return;
            if (request.Component == "appendblock" && !pausedAppend)
            {
                pausedAppend = true;
                appendReached.SetResult();
                await resumeAppend.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            if (!afterReset && (request.Method == "DELETE" || request.IsReset) && !pausedRewrite)
            {
                pausedRewrite = true;
                rewriteReached.SetResult();
                await resumeRewrite.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        store.AfterRequest = async request =>
        {
            if (afterReset && request.Name == "experiment.jsonl" && request.IsReset && !pausedRewrite)
            {
                pausedRewrite = true;
                rewriteReached.SetResult();
                await resumeRewrite.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        var service = CreateService(store);
        var upload = service.AddResultAsync("project", "experiment", new Result { Set = "set-a", Ref = "late" });
        await appendReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var optimization = CreateService(store).OptimizeExperimentAsync("project", "experiment");
        await rewriteReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        resumeAppend.SetResult();
        var error = await Record.ExceptionAsync(() => upload);
        resumeRewrite.SetResult();
        await optimization;

        if (error is null) Assert.Contains("\"ref\":\"late\"", store.Text("experiment.jsonl"));
        else Assert.Equal(409, Assert.IsType<HttpException>(error).StatusCode);
        Assert.StartsWith(Header, store.Text("experiment.jsonl"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InterruptedRewriteBlocksWritesAndRecoversWithoutTruncatingBackup()
    {
        using var store = CreateStore();
        var interrupted = false;
        store.AfterRequest = request =>
        {
            if (request.Name == "experiment.jsonl" && request.IsReset && !interrupted)
            {
                interrupted = true;
                throw new IOException("injected termination after canonical reset");
            }
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<Exception>(() => CreateService(store).OptimizeExperimentAsync("project", "experiment"));
        store.AfterRequest = null;
        var writeError = await Assert.ThrowsAsync<HttpException>(() =>
            CreateService(store).AddResultAsync("project", "experiment", new Result { Set = "set-a", Ref = "late" }));
        Assert.Equal(409, writeError.StatusCode);

        await CreateService(store).OptimizeExperimentAsync("project", "experiment");
        Assert.Equal(Original, store.Text("experiment.jsonl"));
        Assert.Null(store.Blobs["experiment.jsonl"].Lease);
        var experiment = await CreateService(store).GetExperimentAsync("project", "experiment");
        Assert.Single(experiment.Results!);
    }

    [Fact]
    public async Task SecondOptimizerCannotModifyFirstOptimizersRecoveryCopy()
    {
        using var store = CreateStore();
        var rewriteReached = Signal();
        var resumeRewrite = Signal();
        var paused = false;
        store.BeforeRequest = async request =>
        {
            if (request.Name == "experiment.jsonl" && (request.IsReset || request.Method == "DELETE") && !paused)
            {
                paused = true;
                rewriteReached.SetResult();
                await resumeRewrite.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        var first = CreateService(store).OptimizeExperimentAsync("project", "experiment");
        await rewriteReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var error = await Record.ExceptionAsync(() => CreateService(store).OptimizeExperimentAsync("project", "experiment"));
        resumeRewrite.SetResult();
        await first;

        Assert.Equal(409, Assert.IsType<HttpException>(error).StatusCode);
        Assert.Equal(Original, store.Text("experiment.jsonl"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LateSourceLeaseIsRecoveredEvenAfterAnotherOwnerCompletes(bool restored, bool anotherCompaction)
    {
        using var store = CreateStore();
        var reached = Signal();
        var resume = Signal();
        var paused = false;
        store.BeforeRequest = async request =>
        {
            if (!paused && request.Name == "experiment.jsonl" &&
                request.Headers.GetValueOrDefault("x-ms-lease-action") == "acquire")
            {
                paused = true;
                reached.SetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            if (restored && paused && request.Name == ".compaction/experiment-compaction.json" && request.IsReset &&
                JObject.Parse(Encoding.UTF8.GetString(request.Body))["Phase"]?.Value<string>() == "complete")
                throw new IOException("second owner stopped after restoring and releasing the source");
        };
        var first = CreateService(store).OptimizeExperimentAsync("project", "experiment");
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ExpireControlLease(store);
        await CreateService(store).RecoverCompactionsAsync();
        if (anotherCompaction) await CreateService(store).OptimizeExperimentAsync("project", "experiment");
        store.Blobs["experiment.jsonl"].Content = [.. store.Blobs["experiment.jsonl"].Content,
            .. Encoding.UTF8.GetBytes("{\"x\":\"R\",\"set\":\"set-a\",\"ref\":\"after-takeover\"}\n")];
        store.Blobs["experiment.jsonl"].Version++;
        resume.SetResult();
        Assert.NotNull(await Record.ExceptionAsync(() => first));
        Assert.NotNull(store.Blobs["experiment.jsonl"].Lease);
        store.BeforeRequest = null;

        await CreateService(store).RecoverCompactionsAsync();

        Assert.Null(store.Blobs["experiment.jsonl"].Lease);
        var experiment = await CreateService(store).GetExperimentAsync("project", "experiment");
        Assert.Equal(2, experiment.Results!.Count);
        Assert.Contains(experiment.Results, result => result.Ref == "after-takeover");
        await CreateService(store).AddResultAsync("project", "experiment", new Result { Set = "set-a", Ref = "after-recovery" });
        Assert.Single(await CreateService(store).GetExperimentsAsync("project"));
    }

    [Fact]
    public async Task LateRecoveryCopyCreationIsRemovedByASubsequentScan()
    {
        using var store = CreateStore();
        var reached = Signal();
        var resume = Signal();
        var paused = false;
        string? lateCopy = null;
        store.BeforeRequest = async request =>
        {
            if (!paused && request.Name.Contains("-optimizing-", StringComparison.Ordinal) && request.IsReset)
            {
                paused = true;
                lateCopy = request.Name;
                reached.SetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        var first = CreateService(store).OptimizeExperimentAsync("project", "experiment");
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ExpireControlLease(store);
        await CreateService(store).RecoverCompactionsAsync();
        resume.SetResult();
        Assert.NotNull(await Record.ExceptionAsync(() => first));
        Assert.True(store.Blobs.ContainsKey(lateCopy!));
        store.BeforeRequest = null;

        await CreateService(store).RecoverCompactionsAsync();

        Assert.DoesNotContain(store.Blobs.Keys, name => name.Contains("-optimizing-", StringComparison.Ordinal));
        Assert.Equal(Original, store.Text("experiment.jsonl"));
        Assert.Null(store.Blobs["experiment.jsonl"].Lease);
    }

    [Fact]
    public async Task GlobalControlSerializesDifferentExperimentsButNotTheirProducers()
    {
        using var store = CreateStore();
        store.Seed("other.jsonl", "{\"name\":\"other\",\"hypothesis\":\"test\"}\n" + ResultRecord);
        var reached = Signal();
        var resume = Signal();
        store.BeforeRequest = async request =>
        {
            if (request.Name == "experiment.jsonl" && request.IsReset)
            {
                reached.SetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        var first = CreateService(store).OptimizeExperimentAsync("project", "experiment");
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var error = await Record.ExceptionAsync(() => CreateService(store).OptimizeExperimentAsync("project", "other"));
        await CreateService(store).AddResultAsync("project", "other", new Result { Set = "set-a", Ref = "concurrent" });
        resume.SetResult();
        await first;

        Assert.Equal(409, Assert.IsType<HttpException>(error).StatusCode);
        Assert.Equal(2, (await CreateService(store).GetExperimentAsync("project", "other")).Results!.Count);
    }

    [Fact]
    public async Task DelayedStateWriteCannotOverwriteACompletedTakeover()
    {
        using var store = CreateStore();
        var reached = Signal();
        var resume = Signal();
        var paused = false;
        store.BeforeRequest = async request =>
        {
            if (!paused && request.Name == ".compaction/experiment-compaction.json" && request.IsReset &&
                JObject.Parse(Encoding.UTF8.GetString(request.Body))["Phase"]?.Value<string>() == "restoring")
            {
                paused = true;
                reached.SetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        var first = CreateService(store).OptimizeExperimentAsync("project", "experiment");
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ExpireControlLease(store);
        await CreateService(store).RecoverCompactionsAsync();
        var completed = store.Text(".compaction/experiment-compaction.json");
        await CreateService(store).AddResultAsync("project", "experiment", new Result { Set = "set-a", Ref = "after" });
        resume.SetResult();
        Assert.Equal(409, (await Assert.ThrowsAsync<HttpException>(() => first)).StatusCode);

        Assert.Equal(completed, store.Text(".compaction/experiment-compaction.json"));
        Assert.Equal(2, (await CreateService(store).GetExperimentAsync("project", "experiment")).Results!.Count);
        Assert.Null(store.Blobs["experiment.jsonl"].Lease);
    }

    [Fact]
    public async Task OrphanSweepOnlyDeletesOwnedCopiesWithAnUnlockedExistingSource()
    {
        using var store = CreateStore();
        var orphan = ".compaction/experiment-optimizing-" + Guid.NewGuid().ToString("N") + ".jsonl";
        var missing = ".compaction/missing-optimizing-" + Guid.NewGuid().ToString("N") + ".jsonl";
        var ordinary = "experiment-optimizing-" + Guid.NewGuid().ToString("N") + ".jsonl";
        store.Seed(orphan, Original);
        store.Seed(missing, Original);
        store.Seed(ordinary, "{\"name\":\"" + ordinary[..^6] + "\"}\n");
        store.Seed("experiment-optimizing.jsonl", Original);
        store.Seed(".compaction/unrelated.jsonl", "preserve");
        store.BeforeRequest = request =>
        {
            if (request.Name == orphan && request.Method == "DELETE")
                store.Blobs[orphan].Version++;
            return Task.CompletedTask;
        };

        await CreateService(store).RecoverCompactionsAsync();
        Assert.True(store.Blobs.ContainsKey(orphan));
        store.BeforeRequest = null;
        await CreateService(store).RecoverCompactionsAsync();

        Assert.False(store.Blobs.ContainsKey(orphan));
        Assert.True(store.Blobs.ContainsKey(missing));
        Assert.True(store.Blobs.ContainsKey(ordinary));
        Assert.Equal(Original, store.Text("experiment-optimizing.jsonl"));
        Assert.Equal("preserve", store.Text(".compaction/unrelated.jsonl"));
    }

    [Theory]
    [InlineData("snapshots")]
    [InlineData("io")]
    [InlineData("listing")]
    public async Task RecoveryFailureDoesNotPreventOtherCopiesOrProjectsFromRecovering(string failure)
    {
        using var store = CreateStore();
        store.Seed("experiment.jsonl", Original, container: "other");
        await CreateService(store).OptimizeExperimentAsync("other", "experiment");
        var state = JObject.Parse(Encoding.UTF8.GetString(store.Containers["other"][".compaction/experiment-compaction.json"].Content));
        store.Containers["other"]["experiment.jsonl"].Lease = state["LeaseIds"]![0]!.Value<string>();
        var failedCopy = ".compaction/experiment-optimizing-" + Guid.NewGuid().ToString("N") + ".jsonl";
        var goodCopy = ".compaction/experiment-optimizing-" + Guid.NewGuid().ToString("N") + ".jsonl";
        store.Seed(failedCopy, Original);
        store.Seed(goodCopy, Original);
        var logger = new RecordingLogger();
        var injected = false;
        store.BeforeRequest = request =>
        {
            if (request.Container == "project" &&
                (failure == "listing" ? request.Component == "list" : request.Name == failedCopy && request.Method == "DELETE"))
            {
                injected = true;
                if (failure == "io") throw new IOException("copy unavailable");
                throw new RequestFailedException(409, "injected storage failure", "SnapshotsPresent", null);
            }
            return Task.CompletedTask;
        };

        await CreateService(store, logger: logger).RecoverCompactionsAsync();

        Assert.True(injected);
        Assert.True(store.Blobs.ContainsKey(failedCopy));
        if (failure != "listing") Assert.False(store.Blobs.ContainsKey(goodCopy));
        Assert.Null(store.Containers["other"]["experiment.jsonl"].Lease);
        Assert.Equal(Original, Encoding.UTF8.GetString(store.Containers["other"]["experiment.jsonl"].Content));
        Assert.Contains(logger.Entries, entry => entry.Exception is not null &&
            entry.Message.Contains("project=project", StringComparison.Ordinal) &&
            entry.Message.Contains(failure == "listing" ? "compaction.recovery_project_failed" : failedCopy, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("ownership")]
    [InlineData("renewal")]
    [InlineData("operation-canceled")]
    public async Task OrphanSweepStopsOnCancellationOrOwnershipLoss(string failure)
    {
        using var store = CreateStore();
        using var cancellation = new CancellationTokenSource();
        var orphan = ".compaction/experiment-optimizing-" + Guid.NewGuid().ToString("N") + ".jsonl";
        store.Seed(orphan, Original);
        store.BeforeRequest = request =>
        {
            if (failure == "renewal" && request.Name == ".experiment-catalog-compaction" &&
                request.Headers.GetValueOrDefault("x-ms-lease-action") == "renew")
                throw new RequestFailedException(503, "ownership could not be confirmed", "ServerBusy", null);
            if (failure == "operation-canceled" && request.Name == orphan && request.Method == "DELETE")
                throw new OperationCanceledException("interrupted cleanup");
            return Task.CompletedTask;
        };
        store.AfterRequest = request =>
        {
            if (request.Name == "experiment.jsonl" && request.Method == "HEAD")
            {
                if (failure == "cancel") cancellation.Cancel();
                if (failure == "ownership") ExpireControlLease(store);
            }
            return Task.CompletedTask;
        };

        var error = await Record.ExceptionAsync(() => CreateService(store).RecoverCompactionsAsync(cancellation.Token));

        if (failure == "ownership") Assert.Equal(409, Assert.IsType<HttpException>(error).StatusCode);
        else if (failure == "renewal") Assert.Equal(503, Assert.IsType<RequestFailedException>(error).Status);
        else Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.True(store.Blobs.ContainsKey(orphan));
        Assert.DoesNotContain(store.Requests, request => request.Name == orphan && request.Method == "DELETE");
    }

    [Fact]
    public async Task RecoveryStopsWhenGlobalOwnershipIsLostInsideAJournal()
    {
        using var store = CreateStore();
        await CreateService(store).OptimizeExperimentAsync("project", "experiment");
        var state = JObject.Parse(store.Text(".compaction/experiment-compaction.json"));
        store.Blobs["experiment.jsonl"].Lease = state["LeaseIds"]![0]!.Value<string>();
        store.AfterRequest = request =>
        {
            if (request.Name == "experiment.jsonl" && request.Method == "HEAD") ExpireControlLease(store);
            return Task.CompletedTask;
        };

        var error = await Assert.ThrowsAsync<HttpException>(() => CreateService(store).RecoverCompactionsAsync());

        Assert.Equal(409, error.StatusCode);
        Assert.NotNull(store.Blobs["experiment.jsonl"].Lease);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("experiment")]
    public async Task ScheduledOptimizationLogsFailuresAndContinues(string failure)
    {
        using var store = CreateStore();
        store.Seed("experiment.jsonl", Original, container: "other");
        store.Seed("healthy.jsonl", "{\"name\":\"healthy\",\"hypothesis\":\"test\"}\n" + ResultRecord);
        var logger = new RecordingLogger();
        var injected = false;
        store.BeforeRequest = request =>
        {
            if (request.Container == "project" &&
                (failure == "project" ? request.Component == "list" :
                    request.Name == ".compaction/experiment-compaction.json" && request.IsReset))
            {
                injected = true;
                throw new IOException("injected optimization setup failure");
            }
            return Task.CompletedTask;
        };

        await CreateService(store, new Config { MINUTES_TO_BE_IDLE = 0 }, logger).OptimizeAsync();

        Assert.True(injected);
        Assert.Equal(1, store.Containers["other"]["experiment.jsonl"].Blocks);
        if (failure == "experiment") Assert.Equal(1, store.Blobs["healthy.jsonl"].Blocks);
        Assert.Contains(logger.Entries, entry => entry.Exception is not null &&
            entry.Message.Contains(failure == "project" ? "compaction.optimization_project_failed" : "compaction.optimization_failed",
                StringComparison.Ordinal) &&
            entry.Message.Contains("project=project", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SweepMayRemoveChangedBackupAfterVerifiedRestorationWithoutReplayingIt()
    {
        using var store = CreateStore();
        store.BeforeRequest = request =>
        {
            if (request.Name.Contains("-optimizing-", StringComparison.Ordinal) && request.Method == "DELETE")
                throw new IOException("cleanup unavailable");
            return Task.CompletedTask;
        };
        var service = CreateService(store);
        await service.OptimizeExperimentAsync("project", "experiment");
        await service.AddResultAsync("project", "experiment", new Result { Set = "set-a", Ref = "after" });
        var restored = store.Text("experiment.jsonl");
        var backup = store.Blobs.Single(pair => pair.Key.Contains("-optimizing-", StringComparison.Ordinal));
        backup.Value.Content = Encoding.UTF8.GetBytes("changed disposable backup");
        backup.Value.Version++;
        store.BeforeRequest = null;

        await service.RecoverCompactionsAsync();
        await service.RecoverCompactionsAsync();

        Assert.Equal(restored, store.Text("experiment.jsonl"));
        Assert.Null(store.Blobs["experiment.jsonl"].Lease);
        Assert.False(store.Blobs.ContainsKey(backup.Key));
        Assert.Equal("false", store.Blobs[".compaction/experiment-compaction.json"].Metadata["cleanup_pending"]);
    }

    [Fact]
    public async Task ReadsDuringRewriteReturnConflictInsteadOfEmptyOrPartialExperiment()
    {
        using var store = CreateStore();
        var resetReached = Signal();
        var resume = Signal();
        var paused = false;
        store.AfterRequest = async request =>
        {
            if (request.Name == "experiment.jsonl" && request.IsReset && !paused)
            {
                paused = true;
                resetReached.SetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        var optimization = CreateService(store).OptimizeExperimentAsync("project", "experiment");
        await resetReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var readError = await Record.ExceptionAsync(() => CreateService(store).GetExperimentAsync("project", "experiment"));
        var downloadError = await Record.ExceptionAsync(() => CreateService(store).DownloadExperimentAsync("project", "experiment"));
        var listError = await Record.ExceptionAsync(() => CreateService(store).GetExperimentsAsync("project"));
        resume.SetResult();
        await optimization;

        Assert.Equal(409, Assert.IsType<HttpException>(readError).StatusCode);
        Assert.Equal(409, Assert.IsType<HttpException>(downloadError).StatusCode);
        Assert.Equal(409, Assert.IsType<HttpException>(listError).StatusCode);
    }

    [Fact]
    public async Task CompactionChunksUtf8ByBytesRatherThanCharacters()
    {
        using var store = CreateStore();
        var original = Header + "{\"x\":\"R\",\"set\":\"set-a\",\"payload\":\"" + new string('\u754c', 1_500_000) + "\"}\n";
        store.Seed("experiment.jsonl", original);

        await CreateService(store).OptimizeExperimentAsync("project", "experiment");

        Assert.Equal(Encoding.UTF8.GetBytes(original), store.Blobs["experiment.jsonl"].Content);
        Assert.All(store.Requests.Where(request => request.Component == "appendblock"),
            request => Assert.InRange(request.Body.Length, 1, 4 * 1024 * 1024));
    }

    [Theory]
    [InlineData("source-lease", false)]
    [InlineData("source-lease", true)]
    [InlineData("backup-create", false)]
    [InlineData("backup-create", true)]
    [InlineData("backup-append", false)]
    [InlineData("backup-append", true)]
    [InlineData("backup-verify", false)]
    [InlineData("backup-verify", true)]
    [InlineData("prepared", false)]
    [InlineData("prepared", true)]
    [InlineData("restoring", false)]
    [InlineData("restoring", true)]
    [InlineData("source-reset", false)]
    [InlineData("source-reset", true)]
    [InlineData("source-append", false)]
    [InlineData("source-append", true)]
    [InlineData("source-verify", false)]
    [InlineData("source-verify", true)]
    [InlineData("restored", false)]
    [InlineData("restored", true)]
    [InlineData("source-release", false)]
    [InlineData("source-release", true)]
    [InlineData("complete", false)]
    [InlineData("complete", true)]
    [InlineData("cleanup", false)]
    [InlineData("cleanup", true)]
    public async Task EveryFaultBoundaryRecoversWithoutLosingOrDuplicatingRecords(string boundary, bool after)
    {
        using var store = CreateStore();
        store.Blobs["experiment.jsonl"].Metadata["baseline"] = "set-a";
        var injected = false;
        var rewritten = false;
        Task Inject(InMemoryBlobStorage.Request request)
        {
            if (request.Name == "experiment.jsonl" && request.IsReset) rewritten = true;
            if (!injected && Boundary(request, boundary, rewritten))
            {
                injected = true;
                throw new IOException("injected termination at " + boundary);
            }
            return Task.CompletedTask;
        }
        if (after) store.AfterRequest = Inject;
        else store.BeforeRequest = Inject;
        await Record.ExceptionAsync(() => CreateService(store).OptimizeExperimentAsync("project", "experiment"));
        Assert.True(injected, "Fault boundary was not reached: " + boundary);
        store.BeforeRequest = store.AfterRequest = null;

        await CreateService(store).RecoverCompactionsAsync();
        Assert.Equal(Original, store.Text("experiment.jsonl"));
        Assert.Equal("set-a", store.Blobs["experiment.jsonl"].Metadata["baseline"]);
        Assert.Null(store.Blobs["experiment.jsonl"].Lease);
        Assert.DoesNotContain(store.Blobs.Keys, name => name.Contains("-optimizing-", StringComparison.Ordinal));
        await CreateService(store).AddResultAsync("project", "experiment", new Result { Set = "set-a", Ref = "after" });
        var experiment = await CreateService(store).GetExperimentAsync("project", "experiment");
        Assert.Equal(2, experiment.Results!.Count);
        Assert.Equal(2, experiment.Results.Select(result => result.Ref).Distinct().Count());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task MultiBlockRestoreCanRestartAtEveryAppendBoundary(int block, bool after)
    {
        using var store = CreateStore();
        var original = Header + "{\"x\":\"R\",\"set\":\"set-a\",\"payload\":\"" + new string('x', 9 * 1024 * 1024) + "\"}\n";
        store.Seed("experiment.jsonl", original);
        var count = 0;
        Task Inject(InMemoryBlobStorage.Request request)
        {
            if (request.Name == "experiment.jsonl" && request.Component == "appendblock" && ++count == block)
                throw new IOException("injected copy-back failure");
            return Task.CompletedTask;
        }
        if (after) store.AfterRequest = Inject;
        else store.BeforeRequest = Inject;
        await Assert.ThrowsAnyAsync<Exception>(() => CreateService(store).OptimizeExperimentAsync("project", "experiment"));
        store.BeforeRequest = store.AfterRequest = null;
        await CreateService(store).RecoverCompactionsAsync();
        Assert.Equal(original, store.Text("experiment.jsonl"));
        Assert.Equal(3, store.Blobs["experiment.jsonl"].Blocks);
    }

    [Fact]
    public async Task RecoveryFencesAnExpiredOwnerWithoutAllowingItToOverwriteLaterResults()
    {
        using var store = CreateStore();
        var resetReached = Signal();
        var resume = Signal();
        var paused = false;
        store.BeforeRequest = async request =>
        {
            if (request.Name == "experiment.jsonl" && request.IsReset && !paused)
            {
                paused = true;
                resetReached.SetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        var originalOwner = CreateService(store).OptimizeExperimentAsync("project", "experiment");
        await resetReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ExpireControlLease(store);
        await CreateService(store).RecoverCompactionsAsync();
        await CreateService(store).AddResultAsync("project", "experiment", new Result { Set = "set-a", Ref = "after-takeover" });
        resume.SetResult();
        var staleError = await Record.ExceptionAsync(() => originalOwner);

        Assert.Equal(409, Assert.IsType<HttpException>(staleError).StatusCode);
        var result = await CreateService(store).GetExperimentAsync("project", "experiment");
        Assert.Equal(2, result.Results!.Count);
        Assert.Contains(result.Results, row => row.Ref == "after-takeover");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostLeaseChangeResponseDoesNotLoseRecoveryOwnership(bool after)
    {
        using var store = CreateStore();
        store.BeforeRequest = request =>
        {
            if (request.Name == "experiment.jsonl" && request.IsReset) throw new IOException("first owner terminated");
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<Exception>(() => CreateService(store).OptimizeExperimentAsync("project", "experiment"));
        store.BeforeRequest = null;
        var injected = false;
        Task Inject(InMemoryBlobStorage.Request request)
        {
            if (!injected && request.Component == "lease" && request.Headers.GetValueOrDefault("x-ms-lease-action") == "change")
            {
                injected = true;
                throw new IOException("lease change response lost");
            }
            return Task.CompletedTask;
        }
        if (after) store.AfterRequest = Inject;
        else store.BeforeRequest = Inject;
        await Record.ExceptionAsync(() => CreateService(store).OptimizeExperimentAsync("project", "experiment"));
        Assert.True(injected);
        store.BeforeRequest = store.AfterRequest = null;

        await CreateService(store).RecoverCompactionsAsync();
        Assert.Equal(Original, store.Text("experiment.jsonl"));
        Assert.Null(store.Blobs["experiment.jsonl"].Lease);
    }

    [Fact]
    public async Task LostReleaseResponseNeverReplaysBackupOverNewlyAcceptedResults()
    {
        using var store = CreateStore();
        var lost = false;
        store.AfterRequest = request =>
        {
            if (!lost && request.Name == "experiment.jsonl" &&
                request.Headers.GetValueOrDefault("x-ms-lease-action") == "release")
            {
                lost = true;
                throw new IOException("release response lost");
            }
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<Exception>(() => CreateService(store).OptimizeExperimentAsync("project", "experiment"));
        store.AfterRequest = null;
        // Represents an old writer that passed its marker check before compaction.
        store.Blobs["experiment.jsonl"].Content = [.. store.Blobs["experiment.jsonl"].Content,
            .. Encoding.UTF8.GetBytes("{\"x\":\"R\",\"set\":\"set-a\",\"ref\":\"accepted-after-release\"}\n")];
        store.Blobs["experiment.jsonl"].Blocks++;
        store.Blobs["experiment.jsonl"].Version++;
        await CreateService(store).RecoverCompactionsAsync();

        var result = await CreateService(store).GetExperimentAsync("project", "experiment");
        Assert.Equal(2, result.Results!.Count);
        Assert.Contains(result.Results, row => row.Ref == "accepted-after-release");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InFlightReadsAreConditionedOnTheOriginalGeneration(bool download)
    {
        using var store = CreateStore();
        var readReached = Signal();
        var resume = Signal();
        var paused = false;
        store.BeforeRequest = async request =>
        {
            if (!paused && request.Name == "experiment.jsonl" && request.Method == "GET")
            {
                paused = true;
                readReached.SetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        var service = CreateService(store);
        Task read = download ? service.DownloadExperimentAsync("project", "experiment") : service.GetExperimentAsync("project", "experiment");
        await readReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await CreateService(store).OptimizeExperimentAsync("project", "experiment");
        resume.SetResult();
        var error = await Record.ExceptionAsync(() => read);
        Assert.Equal(409, Assert.IsType<HttpException>(error).StatusCode);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("partial")]
    public async Task LegacyRecoveryArtifactsAreNeverTruncatedOrGuessedAt(string source)
    {
        using var store = CreateStore();
        store.Seed("experiment-optimizing.jsonl", Original);
        if (source == "missing") store.Blobs.Remove("experiment.jsonl");
        else store.Seed("experiment.jsonl", source == "empty" ? "" : Header);

        var error = await Assert.ThrowsAsync<HttpException>(() => CreateService(store).OptimizeExperimentAsync("project", "experiment"));

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(Original, store.Text("experiment-optimizing.jsonl"));
        Assert.DoesNotContain(store.Requests, request => request.Name == "experiment-optimizing.jsonl" && request.Method == "PUT");
    }

    [Fact]
    public async Task InvalidRecoveryChecksumCannotReplaceCanonicalDataOrReleaseItsProtection()
    {
        using var store = CreateStore();
        store.BeforeRequest = request =>
        {
            if (request.Name == "experiment.jsonl" && request.IsReset) throw new IOException("terminated before rewrite");
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<Exception>(() => CreateService(store).OptimizeExperimentAsync("project", "experiment"));
        store.BeforeRequest = null;
        var backup = store.Blobs.Single(pair => pair.Key.Contains("-optimizing-", StringComparison.Ordinal)).Value;
        backup.Content[0] = (byte)'X';

        await Assert.ThrowsAsync<InvalidDataException>(() => CreateService(store).OptimizeExperimentAsync("project", "experiment"));
        await CreateService(store).RecoverCompactionsAsync();

        Assert.Equal(Original, store.Text("experiment.jsonl"));
        Assert.NotNull(store.Blobs["experiment.jsonl"].Lease);
        Assert.Contains(store.Blobs.Keys, name => name.Contains("-optimizing-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InFlightMetadataMutationIsRejectedByTheSourceLease()
    {
        using var store = CreateStore();
        store.Blobs["experiment.jsonl"].Metadata["other"] = "preserved";
        var metadataReached = Signal();
        var resumeMetadata = Signal();
        var rewriteReached = Signal();
        var resumeRewrite = Signal();
        store.BeforeRequest = async request =>
        {
            if (request.Name == "experiment.jsonl" && request.Component == "metadata")
            {
                metadataReached.SetResult();
                await resumeMetadata.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            if (request.Name == "experiment.jsonl" && request.IsReset)
            {
                rewriteReached.SetResult();
                await resumeRewrite.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        var edit = CreateService(store).SetExperimentDisplayAsync("project", "experiment", new CardDisplay { Note = "late" });
        await metadataReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var optimize = CreateService(store).OptimizeExperimentAsync("project", "experiment");
        await rewriteReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        resumeMetadata.SetResult();
        var error = await Record.ExceptionAsync(() => edit);
        resumeRewrite.SetResult();
        await optimize;

        Assert.Equal(409, Assert.IsType<HttpException>(error).StatusCode);
        Assert.Equal("preserved", store.Blobs["experiment.jsonl"].Metadata["other"]);
        Assert.False(store.Blobs["experiment.jsonl"].Metadata.ContainsKey("display_note_b64"));
    }

    [Fact]
    public async Task CleanupFailureDoesNotBlockWritesAndIsRetriedByRecovery()
    {
        using var store = CreateStore();
        store.BeforeRequest = request =>
        {
            if (request.Name.Contains("-optimizing-", StringComparison.Ordinal) && request.Method == "DELETE")
                throw new IOException("cleanup unavailable");
            return Task.CompletedTask;
        };
        await CreateService(store).OptimizeExperimentAsync("project", "experiment");
        await CreateService(store).AddResultAsync("project", "experiment", new Result { Set = "set-a", Ref = "after" });
        Assert.Contains(store.Blobs.Keys, name => name.Contains("-optimizing-", StringComparison.Ordinal));
        store.BeforeRequest = null;
        await CreateService(store).RecoverCompactionsAsync();

        Assert.DoesNotContain(store.Blobs.Keys, name => name.Contains("-optimizing-", StringComparison.Ordinal));
        Assert.Equal("false", store.Blobs[".compaction/experiment-compaction.json"].Metadata["cleanup_pending"]);
        Assert.Equal(2, (await CreateService(store).GetExperimentAsync("project", "experiment")).Results!.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupDoesNotSwallowCancellationAfterRestoration(bool cancelCaller)
    {
        using var store = CreateStore();
        using var cancellation = new CancellationTokenSource();
        store.BeforeRequest = request =>
        {
            if (request.Name.Contains("-optimizing-", StringComparison.Ordinal) && request.Method == "DELETE")
            {
                if (cancelCaller) cancellation.Cancel();
                throw new OperationCanceledException("interrupted cleanup", cancellation.Token);
            }
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateService(store).OptimizeExperimentAsync("project", "experiment", cancellation.Token));

        Assert.Equal(Original, store.Text("experiment.jsonl"));
        Assert.Null(store.Blobs["experiment.jsonl"].Lease);
        Assert.Contains(store.Blobs.Keys, name => name.Contains("-optimizing-", StringComparison.Ordinal));
        store.BeforeRequest = null;
        await CreateService(store).RecoverCompactionsAsync();
        Assert.DoesNotContain(store.Blobs.Keys, name => name.Contains("-optimizing-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingExperimentsStillReturnGenuineNotFoundForWritesDownloadsAndOptimization()
    {
        using var store = CreateStore();
        var service = CreateService(store);
        var write = await Assert.ThrowsAsync<HttpException>(() =>
            service.AddResultAsync("project", "missing", new Result { Set = "set-a" }));
        var download = await Assert.ThrowsAsync<HttpException>(() => service.DownloadExperimentAsync("project", "missing"));
        var optimize = await Assert.ThrowsAsync<HttpException>(() => service.OptimizeExperimentAsync("project", "missing"));
        Assert.Equal(404, write.StatusCode);
        Assert.Equal(404, download.StatusCode);
        Assert.Equal(404, optimize.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetriedAppendWithLostSuccessResponseCannotDuplicateCompactionBlocks(bool backup)
    {
        using var store = CreateStore();
        var injected = false;
        store.AfterRequest = request =>
        {
            if (!injected && request.Component == "appendblock" &&
                (backup ? request.Name.Contains("-optimizing-", StringComparison.Ordinal) : request.Name == "experiment.jsonl"))
            {
                injected = true;
                throw new RequestFailedException(412, "simulated retry of a successful append",
                    "AppendPositionConditionNotMet", null);
            }
            return Task.CompletedTask;
        };
        await CreateService(store).OptimizeExperimentAsync("project", "experiment");
        Assert.True(injected);
        Assert.Equal(Original, store.Text("experiment.jsonl"));
        Assert.Equal(1, store.Blobs["experiment.jsonl"].Blocks);
    }

    [Fact]
    public async Task FailedConditionedReadCannotPublishPartialOrMislabeledCacheContent()
    {
        using var store = CreateStore();
        var folder = Path.Combine(Path.GetTempPath(), "catalog-compaction-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var readReached = Signal();
            var resume = Signal();
            var paused = false;
            store.BeforeRequest = async request =>
            {
                if (!paused && request.Name == "experiment.jsonl" && request.Method == "GET")
                {
                    paused = true;
                    readReached.SetResult();
                    await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
            };
            var service = CreateService(store, new Config { AZURE_STORAGE_CACHE_FOLDER = folder });
            var read = service.GetExperimentAsync("project", "experiment");
            await readReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await CreateService(store).OptimizeExperimentAsync("project", "experiment");
            resume.SetResult();
            Assert.Equal(409, (await Assert.ThrowsAsync<HttpException>(() => read)).StatusCode);
            Assert.Empty(Directory.GetFiles(folder));
            Assert.Single((await service.GetExperimentAsync("project", "experiment")).Results!);
            var cached = Assert.Single(Directory.GetFiles(folder));
            Assert.Equal(Original, await File.ReadAllTextAsync(cached));
            Assert.Single((await service.GetExperimentAsync("project", "experiment")).Results!);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task CancellationAfterResetKeepsSourceProtectedUntilRecovery()
    {
        using var store = CreateStore();
        using var cancellation = new CancellationTokenSource();
        store.AfterRequest = request =>
        {
            if (request.Name == "experiment.jsonl" && request.IsReset) cancellation.Cancel();
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateService(store).OptimizeExperimentAsync("project", "experiment", cancellation.Token));
        Assert.NotNull(store.Blobs["experiment.jsonl"].Lease);
        store.AfterRequest = null;
        await CreateService(store).RecoverCompactionsAsync();
        Assert.Equal(Original, store.Text("experiment.jsonl"));
        Assert.Null(store.Blobs["experiment.jsonl"].Lease);
    }

    [Fact]
    public async Task CompactionStateCannotCollideWithTagsOrAppearInTheTagList()
    {
        using var store = CreateStore();
        store.Seed("tag_team.jsonl", "{\"name\":\"tag_team\",\"hypothesis\":\"test\"}\n" + ResultRecord);
        store.Seed("tag_team-compaction.json", "{\"name\":\"team-compaction\",\"description\":\"preserve this tag\"}");
        var originalTag = store.Text("tag_team-compaction.json");
        var service = CreateService(store);

        await service.OptimizeExperimentAsync("project", "tag_team");

        Assert.Equal(originalTag, store.Text("tag_team-compaction.json"));
        Assert.Equal(new[] { "team-compaction" }, await service.ListTagsAsync("project"));
        await service.AddResultAsync("project", "tag_team", new Result { Set = "set-a", Ref = "after" });
        Assert.Equal(2, (await service.GetExperimentAsync("project", "tag_team")).Results!.Count);
    }

    private static bool Boundary(InMemoryBlobStorage.Request request, string boundary, bool rewritten)
    {
        var canonical = request.Name == "experiment.jsonl";
        var backup = request.Name.Contains("-optimizing-", StringComparison.Ordinal);
        var leaseAction = request.Headers.GetValueOrDefault("x-ms-lease-action");
        var phase = request.Name == ".compaction/experiment-compaction.json" && request.IsReset
            ? JObject.Parse(Encoding.UTF8.GetString(request.Body))["Phase"]?.Value<string>()
            : null;
        return boundary switch
        {
            "source-lease" => canonical && leaseAction == "acquire",
            "backup-create" => backup && request.IsReset,
            "backup-append" => backup && request.Component == "appendblock",
            "backup-verify" => backup && request.Method == "GET",
            "source-reset" => canonical && request.IsReset,
            "source-append" => canonical && request.Component == "appendblock",
            "source-verify" => rewritten && canonical && request.Method == "GET",
            "source-release" => canonical && leaseAction == "release",
            "complete" => rewritten && phase == "complete",
            "cleanup" => backup && request.Method == "DELETE",
            _ => phase == boundary,
        };
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void ExpireControlLease(InMemoryBlobStorage store) =>
        store.ExpireLease(".experiment-catalog-compaction", "$root");

    private static InMemoryBlobStorage CreateStore()
    {
        var store = new InMemoryBlobStorage();
        store.Seed("experiment.jsonl", Original);
        return store;
    }

    private static AzureBlobStorageService CreateService(
        InMemoryBlobStorage store, Config? configuration = null, ILogger<AzureBlobStorageService>? logger = null)
    {
        var options = new BlobClientOptions
        {
            Transport = new HttpClientTransport(new HttpClient(store, disposeHandler: false)),
            Retry = { MaxRetries = 0 },
        };
        var client = new BlobServiceClient(new Uri("http://127.0.0.1:10000/account"), options);
        return CreateService(client, configuration, logger);
    }

    internal static AzureBlobStorageService CreateService(
        BlobServiceClient client, Config? configuration = null, ILogger<AzureBlobStorageService>? logger = null)
    {
        var config = new TestConfigFactory(configuration ?? new Config { AZURE_STORAGE_CACHE_FOLDER = "" });
        var service = new AzureBlobStorageService(config, new DefaultAzureCredential(), new ConcurrencyService(config),
            logger ?? NullLogger<AzureBlobStorageService>.Instance);
        typeof(AzureBlobStorageService).GetField("blobServiceClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, client);
        return service;
    }

    private sealed class RecordingLogger : ILogger<AzureBlobStorageService>
    {
        public List<(string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((formatter(state, exception), exception));
    }

    private sealed class TestConfigFactory(Config config) : IConfigFactory<IConfig>
    {
        public Task<IConfig> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IConfig>(config);
    }
}
