using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Catalog;

internal sealed class AppendBlobCompaction(ILogger logger, BlobCompactionOwnership ownership)
{
    internal const string StatePrefix = ".compaction/";
    internal const string StateSuffix = "-compaction.json";
    private const int BlockSize = 4 * 1024 * 1024;
    private const string Complete = "complete";
    private const string Preparing = "preparing";
    private const string Prepared = "prepared";
    private const string Restoring = "restoring";
    private const string Restored = "restored";

    private sealed class State
    {
        [JsonIgnore]
        public ETag? ETag { get; set; }
        public int Version { get; set; } = 1;
        public string Phase { get; set; } = Complete;
        public string RunId { get; set; } = Guid.NewGuid().ToString("N");
        public List<string> LeaseIds { get; set; } = [];
        public string? RecoveryName { get; set; }
        public string? RecoveryETag { get; set; }
        public List<string> RetiredCopies { get; set; } = [];
        public long Length { get; set; }
        public string? Hash { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = [];
        public BlobHttpHeaders Headers { get; set; } = new();
    }

    internal static HttpException Conflict() =>
        new(409, "experiment is being optimized or requires compaction recovery. Please retry.");

    internal static bool IsContention(RequestFailedException exception) =>
        exception.Status is 409 or 412 &&
        (exception.ErrorCode?.StartsWith("Lease", StringComparison.Ordinal) == true ||
         exception.ErrorCode is "ConditionNotMet" or "AppendPositionConditionNotMet");

    internal static async Task EnsureAvailableAsync(
        BlobContainerClient container, string experiment, CancellationToken cancellationToken)
    {
        try
        {
            var properties = await container.GetBlobClient(StatePrefix + experiment + StateSuffix)
                .GetPropertiesAsync(cancellationToken: cancellationToken);
            if (!properties.Value.Metadata.TryGetValue("phase", out var phase) || phase != Complete) throw Conflict();
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            if (await container.GetBlobClient(experiment + "-optimizing.jsonl").ExistsAsync(cancellationToken))
                throw new HttpException(409, "legacy optimization recovery is required; the recovery blob has been preserved.");
        }
    }

    internal async Task RunAsync(
        BlobContainerClient container, string experiment, bool recoveryOnly, CancellationToken cancellationToken)
    {
        using var activity = new Activity("catalog.compaction").Start();
        var source = container.GetAppendBlobClient(experiment + ".jsonl");
        var control = container.GetBlobClient(StatePrefix + experiment + StateSuffix);
        if (await container.GetBlobClient(experiment + "-optimizing.jsonl").ExistsAsync(cancellationToken))
            throw new HttpException(409, "legacy optimization recovery is required; the recovery blob has been preserved.");

        if (!await control.ExistsAsync(cancellationToken))
        {
            if (recoveryOnly) return;
            if (!await source.ExistsAsync(cancellationToken)) throw new HttpException(404, "experiment not found.");
            try
            {
                await SaveAsync(control, new State(), cancellationToken);
            }
            catch (RequestFailedException exception) when (exception.Status is 409 or 412)
            {
                // Another instance may have created the durable control record first.
            }
        }

        string? runId = null;
        try
        {
            var token = cancellationToken;
            var record = await control.DownloadContentAsync(token);
            var state = JsonConvert.DeserializeObject<State>(record.Value.Content.ToString())
                ?? throw new InvalidDataException("compaction state is missing.");
            state.ETag = record.Value.Details.ETag;
            runId = state.RunId;
            if (state.Version != 1 || state.Phase is not (Complete or Preparing or Prepared or Restoring or Restored) ||
                !record.Value.Details.Metadata.TryGetValue("phase", out var recordedPhase) || recordedPhase != state.Phase)
                throw new InvalidDataException("unsupported compaction recovery state; no data was modified.");
            if (state.Phase == Complete)
            {
                var properties = await source.GetPropertiesAsync(cancellationToken: token);
                if (properties.Value.LeaseStatus == LeaseStatus.Locked)
                {
                    var lease = await FenceSourceAsync(source, control, state, token);
                    await lease.ReleaseAsync(cancellationToken: token);
                    Log("orphan_recovered", state, container, experiment);
                }
                await CleanupAsync(container, control, state, token);
                if (recoveryOnly || state.RecoveryName is not null || state.RetiredCopies.Count > 0) return;
                state = new State { Phase = Preparing, LeaseIds = state.LeaseIds, ETag = state.ETag };
                runId = state.RunId;
                await SaveAsync(control, state, token);
            }
            Log("start", state, container, experiment);

            if (state.Phase == Restored)
            {
                // A release may have succeeded before its response was lost. Never
                // replay the old backup over results accepted after that release.
                var properties = await source.GetPropertiesAsync(cancellationToken: token);
                if (properties.Value.LeaseStatus == LeaseStatus.Locked)
                {
                    var lease = await FenceSourceAsync(source, control, state, token);
                    await lease.ReleaseAsync(cancellationToken: token);
                }
            }
            else
            {
                var lease = await FenceSourceAsync(source, control, state, token);
                if (state.Phase == Preparing)
                {
                    var properties = (await source.GetPropertiesAsync(
                        new BlobRequestConditions { LeaseId = lease.LeaseId }, token)).Value;
                    await ValidateHeaderAsync(source, experiment, properties.ETag, token);
                    state.Metadata = new Dictionary<string, string>(properties.Metadata);
                    state.Headers = new BlobHttpHeaders
                    {
                        ContentType = properties.ContentType,
                        ContentEncoding = properties.ContentEncoding,
                        ContentLanguage = properties.ContentLanguage,
                        ContentDisposition = properties.ContentDisposition,
                        CacheControl = properties.CacheControl,
                        ContentHash = properties.ContentHash,
                    };
                    state.Length = properties.ContentLength;
                    if (state.RecoveryName is not null) state.RetiredCopies.Add(state.RecoveryName);
                    state.RecoveryName = StatePrefix + experiment + "-optimizing-" + Guid.NewGuid().ToString("N") + ".jsonl";
                    await SaveAsync(control, state, token);
                    var backup = container.GetAppendBlobClient(state.RecoveryName);
                    await backup.CreateAsync(new AppendBlobCreateOptions
                    {
                        Conditions = new AppendBlobRequestConditions { IfNoneMatch = ETag.All },
                        Metadata = state.Metadata,
                        HttpHeaders = state.Headers,
                    }, token);
                    state.Hash = await CopyAsync(source, backup, properties.ETag, null, token);
                    var backupProperties = (await backup.GetPropertiesAsync(cancellationToken: token)).Value;
                    state.RecoveryETag = backupProperties.ETag.ToString();
                    await VerifyAsync(backup, state, token);
                    state.Phase = Prepared;
                    await SaveAsync(control, state, token);
                    Log("prepared", state, container, experiment);
                }

                if (state.RecoveryName is null || state.RecoveryETag is null || state.Hash is null)
                    throw new InvalidDataException("compaction recovery copy has not been validated.");
                var recovery = container.GetAppendBlobClient(state.RecoveryName);
                await VerifyAsync(recovery, state, token);
                state.Phase = Restoring;
                await SaveAsync(control, state, token);
                Log("restoring", state, container, experiment);

                // Put Blob reinitializes the append blob without deleting it or
                // releasing its infinite lease. Every subsequent append is fenced.
                await source.CreateAsync(new AppendBlobCreateOptions
                {
                    Conditions = new AppendBlobRequestConditions { LeaseId = lease.LeaseId },
                    Metadata = state.Metadata,
                    HttpHeaders = state.Headers,
                }, token);
                await CopyAsync(recovery, source, new ETag(state.RecoveryETag), lease.LeaseId, token);
                await VerifyAsync(source, state, token, matchRecoveryETag: false);
                state.Phase = Restored;
                await SaveAsync(control, state, token);
                Log("restored", state, container, experiment);
                await lease.ReleaseAsync(cancellationToken: token);
            }

            state.Phase = Complete;
            await SaveAsync(control, state, token);
            Log("success", state, container, experiment);
            await CleanupAsync(container, control, state, token);
        }
        catch (RequestFailedException exception) when (IsContention(exception))
        {
            throw Conflict();
        }
        catch (Exception)
        {
            logger.LogError("event_name={event_name} run_id={run_id} trace_id={trace_id} project={project} experiment={experiment}",
                "compaction.failure", runId, Activity.Current?.TraceId.ToString(), container.Name, experiment);
            throw;
        }
    }

    private async Task SaveAsync(BlobClient control, State state, CancellationToken cancellationToken)
    {
        await ownership.EnsureHeldAsync();
        var result = await control.UploadAsync(BinaryData.FromString(JsonConvert.SerializeObject(state)), new BlobUploadOptions
        {
            Conditions = state.ETag is null
                ? new BlobRequestConditions { IfNoneMatch = ETag.All }
                : new BlobRequestConditions { IfMatch = state.ETag },
            Metadata = new Dictionary<string, string>
            {
                ["phase"] = state.Phase,
                ["cleanup_pending"] = state.Phase == Complete && (state.RecoveryName is not null || state.RetiredCopies.Count > 0) ? "true" : "false",
            },
            HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
        }, cancellationToken);
        state.ETag = result.Value.ETag;
    }

    private async Task CleanupAsync(BlobContainerClient container, BlobClient control, State state, CancellationToken token)
    {
        if (state.RecoveryName is null && state.RetiredCopies.Count == 0) return;
        try
        {
            if (state.RecoveryName is not null)
                await container.GetBlobClient(state.RecoveryName).DeleteIfExistsAsync(
                    conditions: new BlobRequestConditions { IfMatch = new ETag(state.RecoveryETag!) },
                    cancellationToken: token);
            state.RecoveryName = null;
            foreach (var retired in state.RetiredCopies)
                await container.GetBlobClient(retired).DeleteIfExistsAsync(cancellationToken: token);
            state.RetiredCopies.Clear();
            await SaveAsync(control, state, token);
        }
        catch (Exception exception) when (!token.IsCancellationRequested && !ownership.Token.IsCancellationRequested &&
            exception is RequestFailedException or IOException)
        {
            logger.LogWarning(exception, "event_name={event_name} run_id={run_id} trace_id={trace_id} project={project} blob={blob}",
                "compaction.cleanup_pending", state.RunId, Activity.Current?.TraceId.ToString(), container.Name, control.Name);
        }
    }

    internal async Task CleanupOrphansAsync(BlobContainerClient container, CancellationToken cancellationToken)
    {
        using var activity = new Activity("catalog.compaction.orphan_cleanup").Start();
        var runId = Guid.NewGuid().ToString("N");
        var candidates = new List<BlobItem>();
        await foreach (var blob in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, StatePrefix, cancellationToken))
        {
            var name = blob.Name[StatePrefix.Length..];
            var separator = name.LastIndexOf("-optimizing-", StringComparison.Ordinal);
            if (separator <= 0 || !name.EndsWith(".jsonl", StringComparison.Ordinal) ||
                !Guid.TryParseExact(name[(separator + 12)..^6], "N", out _)) continue;
            candidates.Add(blob);
        }
        foreach (var blob in candidates.Shuffle())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var separator = blob.Name.LastIndexOf("-optimizing-", StringComparison.Ordinal);
            var experiment = blob.Name[StatePrefix.Length..separator];
            var source = container.GetBlobClient(experiment + ".jsonl");
            try
            {
                var properties = await source.GetPropertiesAsync(cancellationToken: cancellationToken);
                if (properties.Value.LeaseStatus == LeaseStatus.Locked) continue;
                await ownership.EnsureHeldAsync();
                await container.GetBlobClient(blob.Name).DeleteIfExistsAsync(
                    conditions: new BlobRequestConditions { IfMatch = blob.Properties.ETag },
                    cancellationToken: cancellationToken);
            }
            catch (RequestFailedException exception) when (!cancellationToken.IsCancellationRequested &&
                !ownership.Token.IsCancellationRequested && (exception.Status == 404 || IsContention(exception)))
            {
                // Preserve copies with missing sources or changed generations.
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                !ownership.Token.IsCancellationRequested && exception is RequestFailedException or IOException)
            {
                logger.LogWarning(exception,
                    "event_name=compaction.orphan_cleanup_failed run_id={run_id} trace_id={trace_id} project={project} experiment={experiment} blob={blob}",
                    runId, Activity.Current?.TraceId.ToString(), container.Name, experiment, blob.Name);
            }
        }
    }

    private async Task<BlobLeaseClient> FenceSourceAsync(
        AppendBlobClient source, BlobClient control, State state, CancellationToken cancellationToken)
    {
        var previous = state.LeaseIds.ToArray();
        var next = Guid.NewGuid().ToString();
        // Persist both sides of a lease change before sending it: a lost response
        // or a crash cannot leave recovery unable to identify the active lease.
        state.LeaseIds.Insert(0, next);
        await SaveAsync(control, state, cancellationToken);
        var lease = source.GetBlobLeaseClient(next);
        try
        {
            await lease.AcquireAsync(BlobLeaseClient.InfiniteLeaseDuration, cancellationToken: cancellationToken);
        }
        catch (RequestFailedException exception) when (IsContention(exception))
        {
            var changed = false;
            foreach (var candidate in previous)
            {
                try
                {
                    await source.GetBlobLeaseClient(candidate).ChangeAsync(next, cancellationToken: cancellationToken);
                    changed = true;
                    break;
                }
                catch (RequestFailedException failure) when (IsContention(failure))
                {
                }
            }
            if (!changed) throw Conflict();
        }
        await SaveAsync(control, state, cancellationToken);
        return lease;
    }

    private static async Task ValidateHeaderAsync(
        AppendBlobClient source, string experiment, ETag etag, CancellationToken cancellationToken)
    {
        await using var stream = await source.OpenReadAsync(new BlobOpenReadOptions(false)
        {
            Conditions = new BlobRequestConditions { IfMatch = etag },
        }, cancellationToken);
        using var reader = new StreamReader(stream);
        var header = JsonConvert.DeserializeObject<Experiment>(
            await reader.ReadLineAsync(cancellationToken) ?? throw new InvalidDataException("experiment header is missing."));
        if (header?.Name != experiment) throw new InvalidDataException("experiment header does not match the source.");
    }

    private static async Task<string> CopyAsync(
        AppendBlobClient source, AppendBlobClient target, ETag etag, string? lease, CancellationToken cancellationToken)
    {
        await using var stream = await source.OpenReadAsync(new BlobOpenReadOptions(false)
        {
            Conditions = new BlobRequestConditions { IfMatch = etag },
        }, cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BlockSize];
        long offset = 0;
        int count;
        while ((count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)) > 0)
        {
            hash.AppendData(buffer, 0, count);
            using var block = new MemoryStream(buffer, 0, count, writable: false);
            try
            {
                await target.AppendBlockAsync(block, new AppendBlobAppendBlockOptions
                {
                    Conditions = new AppendBlobRequestConditions { LeaseId = lease, IfAppendPositionEqual = offset },
                }, cancellationToken);
            }
            catch (RequestFailedException exception) when (exception.ErrorCode == "AppendPositionConditionNotMet")
            {
                // The SDK may retry an append whose successful response was lost.
                // The complete-copy hash below still verifies the actual bytes.
                var properties = await target.GetPropertiesAsync(cancellationToken: cancellationToken);
                if (properties.Value.ContentLength != offset + count) throw;
            }
            offset += count;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task VerifyAsync(
        AppendBlobClient blob, State state, CancellationToken cancellationToken, bool matchRecoveryETag = true)
    {
        var properties = (await blob.GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
        if (properties.ContentLength != state.Length ||
            (matchRecoveryETag && properties.ETag != new ETag(state.RecoveryETag!)) ||
            properties.Metadata.Count != state.Metadata.Count ||
            state.Metadata.Any(pair => !properties.Metadata.TryGetValue(pair.Key, out var value) || value != pair.Value) ||
            properties.ContentType != state.Headers.ContentType ||
            properties.ContentEncoding != state.Headers.ContentEncoding ||
            properties.ContentLanguage != state.Headers.ContentLanguage ||
            properties.ContentDisposition != state.Headers.ContentDisposition ||
            properties.CacheControl != state.Headers.CacheControl ||
            !((properties.ContentHash ?? []).SequenceEqual(state.Headers.ContentHash ?? [])))
            throw new InvalidDataException("compaction copy properties do not match the validated source.");
        await using var stream = await blob.OpenReadAsync(new BlobOpenReadOptions(false)
        {
            Conditions = new BlobRequestConditions { IfMatch = properties.ETag },
        }, cancellationToken);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        if (hash != state.Hash) throw new InvalidDataException("compaction copy checksum does not match the validated source.");
    }

    private void Log(string phase, State state, BlobContainerClient container, string experiment) =>
        logger.LogInformation("event_name={event_name} run_id={run_id} trace_id={trace_id} project={project} experiment={experiment}",
            "compaction." + phase, state.RunId, Activity.Current?.TraceId.ToString(), container.Name, experiment);
}
