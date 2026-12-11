using System;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.Storage.Blobs;
using Catalog;
using Microsoft.Extensions.Logging.Abstractions;
using NetBricks;
using Xunit;

namespace Catalog.Tests;

public class StorageConcurrencyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentConnectionsInitializeClientOnce(bool supportDocs)
    {
        var entered = Signal();
        var resume = Signal();
        var calls = 0;
        var factory = new ConfigFactory(async cancellationToken =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await resume.Task.WaitAsync(cancellationToken);
            return ConnectionConfig();
        });
        var service = CreateService(factory, supportDocs);
        using var lifetime = (IDisposable)service;
        var first = Connect(service);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = Connect(service);
        try
        {
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            resume.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Same(await first, await second);
        Assert.Same(await first, await Connect(service));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledConnectionWaiterDoesNotReleaseAnotherCallersLock(bool supportDocs)
    {
        var entered = Signal();
        var resume = Signal();
        var factory = new ConfigFactory(async cancellationToken =>
        {
            entered.TrySetResult();
            await resume.Task.WaitAsync(cancellationToken);
            return ConnectionConfig();
        });
        var service = CreateService(factory, supportDocs);
        using var lifetime = (IDisposable)service;
        var first = Connect(service);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Connect(service, cancellation.Token));
        }
        finally
        {
            resume.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Same(await first, await Connect(service));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedInitializationCanBeRetried(bool supportDocs)
    {
        var calls = 0;
        var factory = new ConfigFactory(_ => Interlocked.Increment(ref calls) == 1
            ? Task.FromException<IConfig>(new InvalidOperationException("configuration unavailable"))
            : Task.FromResult<IConfig>(ConnectionConfig()));
        var service = CreateService(factory, supportDocs);
        using var lifetime = (IDisposable)service;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Connect(service));
        var client = await Connect(service);

        Assert.Same(client, await Connect(service));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledInitializationCanBeRetried(bool supportDocs)
    {
        var entered = Signal();
        var calls = 0;
        var factory = new ConfigFactory(async cancellationToken =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return ConnectionConfig();
        });
        var service = CreateService(factory, supportDocs);
        using var lifetime = (IDisposable)service;
        using var cancellation = new CancellationTokenSource();
        var first = Connect(service, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => first.WaitAsync(TimeSpan.FromSeconds(10)));

        var client = await Connect(service);
        Assert.Same(client, await Connect(service));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task StorageAndSupportingDocumentInitializationAreIndependent()
    {
        var entered = Signal();
        var resume = Signal();
        var calls = 0;
        var factory = new ConfigFactory(async cancellationToken =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await resume.Task.WaitAsync(cancellationToken);
            }
            return ConnectionConfig();
        });
        var storage = CreateService(factory, false);
        var supportDocs = CreateService(factory, true);
        using var storageLifetime = (IDisposable)storage;
        using var supportDocsLifetime = (IDisposable)supportDocs;
        var first = Connect(storage);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Connect(supportDocs).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            resume.TrySetResult();
            await first;
        }
    }

    [Fact]
    public async Task ContainerExistenceChecksDoNotHoldInitializationLock()
    {
        using var store = new InMemoryBlobStorage();
        var entered = Signal();
        var resume = Signal();
        var checks = 0;
        store.BeforeRequest = async request =>
        {
            if (request.Name.Length == 0 && request.Component is null &&
                Interlocked.Increment(ref checks) == 1)
            {
                entered.TrySetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };
        using var service = CreateStorage(store);
        var first = service.GetTagsAsync("project", []);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Empty(await service.GetTagsAsync("project", []).WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            resume.TrySetResult();
            await first;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FanOutIsBoundedPerCallNotAcrossCalls(bool tags)
    {
        using var store = new InMemoryBlobStorage();
        var names = Enumerable.Range(0, 5).Select(index => $"item-{index}").ToArray();
        foreach (var name in names)
            store.Seed(tags ? $"tag_{name}.json" : $"{name}.jsonl",
                tags ? $"{{\"name\":\"{name}\",\"refs\":[]}}" : $"{{\"name\":\"{name}\",\"hypothesis\":\"test\"}}\n");
        var resume = Signal();
        var fourReads = Signal();
        var reads = 0;
        store.BeforeRequest = async request =>
        {
            if (request.Method != "GET" || !names.Any(name =>
                request.Name == (tags ? $"tag_{name}.json" : $"{name}.jsonl"))) return;
            if (Interlocked.Increment(ref reads) == 4) fourReads.TrySetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        using var service = CreateStorage(store, new Config { CONCURRENCY = 2 });
        Task Load() => tags ? service.GetTagsAsync("project", names) : service.GetExperimentsAsync("project");
        var first = Load();
        var second = Load();
        try
        {
            await fourReads.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(4, Volatile.Read(ref reads));
        }
        finally
        {
            resume.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(10, reads);
    }

    private static AzureBlobStorageService CreateStorage(InMemoryBlobStorage store, Config? config = null)
    {
        var options = new BlobClientOptions
        {
            Transport = new HttpClientTransport(new HttpClient(store, disposeHandler: false)),
            Retry = { MaxRetries = 0 },
        };
        return BlobCompactionTests.CreateService(
            new BlobServiceClient(new Uri("http://127.0.0.1:10000/account"), options), config);
    }

    private static Config ConnectionConfig() => new()
    {
        AZURE_STORAGE_ACCOUNT_CONNSTRING = "UseDevelopmentStorage=true",
        AZURE_STORAGE_ACCOUNT_CONNSTRING_FOR_SUPPORT_DOCS = "UseDevelopmentStorage=true",
    };

    private static object CreateService(IConfigFactory<IConfig> factory, bool supportDocs) => supportDocs
        ? new AzureBlobSupportDocsService(factory, new DefaultAzureCredential(),
            NullLogger<AzureBlobStorageService>.Instance)
        : new AzureBlobStorageService(factory, new DefaultAzureCredential(),
            NullLogger<AzureBlobStorageService>.Instance);

    private static Task<BlobServiceClient> Connect(object service, CancellationToken cancellationToken = default) =>
        (Task<BlobServiceClient>)service.GetType().GetMethod("ConnectAsync",
            BindingFlags.Instance | BindingFlags.NonPublic, [typeof(CancellationToken)])!
            .Invoke(service, [cancellationToken])!;

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ConfigFactory(Func<CancellationToken, Task<IConfig>> get) : IConfigFactory<IConfig>
    {
        public Task<IConfig> GetAsync(CancellationToken cancellationToken = default) => get(cancellationToken);
    }
}
