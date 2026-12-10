using System;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Logging;

namespace Catalog;

internal sealed class BlobCompactionOwnership : IAsyncDisposable
{
    internal const string BlobName = ".experiment-catalog-compaction";
    private readonly BlobLeaseClient lease;
    private readonly CancellationTokenSource lifetime;
    private readonly ILogger logger;
    private readonly Task heartbeat;

    private BlobCompactionOwnership(BlobLeaseClient lease, ILogger logger, CancellationToken cancellationToken)
    {
        this.lease = lease;
        this.logger = logger;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        heartbeat = RenewAsync();
    }

    internal CancellationToken Token => lifetime.Token;

    internal static async Task<BlobCompactionOwnership> AcquireAsync(
        BlobServiceClient client, ILogger logger, CancellationToken cancellationToken)
    {
        var container = client.GetBlobContainerClient("$root");
        await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        var control = container.GetBlobClient(BlobName);
        try
        {
            await control.UploadAsync(BinaryData.FromString("catalog compaction ownership"),
                new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } },
                cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status is 409 or 412)
        {
        }
        var lease = control.GetBlobLeaseClient(Guid.NewGuid().ToString());
        try
        {
            await lease.AcquireAsync(TimeSpan.FromSeconds(60), cancellationToken: cancellationToken);
        }
        catch (RequestFailedException exception) when (AppendBlobCompaction.IsContention(exception))
        {
            throw AppendBlobCompaction.Conflict();
        }
        return new BlobCompactionOwnership(lease, logger, cancellationToken);
    }

    internal async Task EnsureHeldAsync()
    {
        try
        {
            Token.ThrowIfCancellationRequested();
            await lease.RenewAsync(cancellationToken: Token);
        }
        catch (RequestFailedException exception) when (AppendBlobCompaction.IsContention(exception))
        {
            lifetime.Cancel();
            throw AppendBlobCompaction.Conflict();
        }
        catch (Exception)
        {
            lifetime.Cancel();
            throw;
        }
    }

    private async Task RenewAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
            while (await timer.WaitForNextTickAsync(Token))
                await EnsureHeldAsync();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            logger.LogWarning("event_name={event_name}", "compaction.owner_lost");
            lifetime.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        await heartbeat;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await lease.ReleaseAsync(cancellationToken: timeout.Token);
        }
        catch (Exception exception) when (exception is RequestFailedException or OperationCanceledException)
        {
            logger.LogWarning("event_name={event_name}", "compaction.owner_release_pending");
        }
        lifetime.Dispose();
    }
}
