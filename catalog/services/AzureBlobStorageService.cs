using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using NetBricks;
using Newtonsoft.Json;

namespace Catalog;

public interface IStorageETagProvider
{
    Task<string?> TryGetComparisonFingerprintAsync(
        string projectName,
        string experimentName,
        string includeTagsStr,
        string excludeTagsStr,
        ComparisonTarget? target,
        CancellationToken cancellationToken);
}

public class AzureBlobStorageService(
    IConfigFactory<IConfig> configFactory,
    DefaultAzureCredential defaultAzureCredential,
    ILogger<AzureBlobStorageService> logger) : IStorageService, IStorageETagProvider, IDisposable
{
    private const int MaxCachedExperiments = 64;
    private const int MaxCachedHeaders = 512;
    private const int MaxCachedBlobs = 512;
    private const int MaxCachedRawBytesPerExperiment = 8 * 1024 * 1024;
    private const int MaxSnapshotBlobs = 2000;

    private sealed record BlobSnapshotItem(
        ETag ETag,
        long ContentLength,
        DateTimeOffset LastModified,
        LeaseStatus? LeaseStatus,
        IDictionary<string, string> Metadata);

    private sealed record ContainerSnapshot(Dictionary<string, BlobSnapshotItem> Blobs);

    private sealed record CachedBlobEntry<T>(ETag ETag, T Value);

    private sealed record CachedHeaderEntry(
        ETag ETag,
        string Name,
        string Hypothesis,
        DateTimeOffset Created);

    private sealed record CachedExperimentEntry(
        ETag ETag,
        Experiment Experiment,
        byte[]? RawBytes,
        long BlobSize,
        int? BlockCount,
        DateTimeOffset LastModified);

    private BlobServiceClient? blobServiceClient;
    private readonly SemaphoreSlim connectLock = new(1, 1);
    // Container metadata rejects IfMatch, so serialize read/modify/write within this instance.
    private readonly SemaphoreSlim projectMetadataLock = new(1, 1);

    private readonly ConcurrentDictionary<string, CachedExperimentEntry> experimentCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedHeaderEntry> experimentHeaderCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedBlobEntry<List<MetricDefinition>>> metricsCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedBlobEntry<List<CustomLink>>> linksCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedBlobEntry<Tag>> tagCache = new(StringComparer.Ordinal);

    private async Task<BlobServiceClient> GetBlobServiceClientAsync(CancellationToken cancellationToken = default)
    {
        if (this.blobServiceClient is not null) return this.blobServiceClient;

        // get configuration
        var config = await configFactory.GetAsync(cancellationToken);

        // create the blob service client using connection string if it doesn't exist
        if (this.blobServiceClient is null && !string.IsNullOrEmpty(config.AZURE_STORAGE_ACCOUNT_CONNSTRING))
        {
            var options = new BlobClientOptions();
            options.AddPolicy(new StorageTelemetryPolicy(), HttpPipelinePosition.PerRetry);
            this.blobServiceClient = new BlobServiceClient(config.AZURE_STORAGE_ACCOUNT_CONNSTRING, options);
        }

        // create the blob service client using account name if it doesn't exist
        if (this.blobServiceClient is null && !string.IsNullOrEmpty(config.AZURE_STORAGE_ACCOUNT_NAME))
        {
            string blobServiceUri = $"https://{config.AZURE_STORAGE_ACCOUNT_NAME}.blob.core.windows.net";
            var options = new BlobClientOptions();
            options.AddPolicy(new StorageTelemetryPolicy(), HttpPipelinePosition.PerRetry);
            this.blobServiceClient = new BlobServiceClient(new Uri(blobServiceUri), defaultAzureCredential, options);
        }

        // throw if no connection string or account name was provided
        if (this.blobServiceClient is null)
        {
            throw new Exception("no connection string or account name was provided.");
        }

        return this.blobServiceClient;
    }

    private async Task<BlobServiceClient> ConnectAsync(CancellationToken cancellationToken = default)
    {
        await connectLock.WaitAsync(cancellationToken);
        try
        {
            var client = await GetBlobServiceClientAsync(cancellationToken);
            return client;
        }
        finally
        {
            connectLock.Release();
        }
    }

    private async Task<BlobContainerClient> ConnectAsync(string projectName, CancellationToken cancellationToken = default)
    {
        var client = await ConnectAsync(cancellationToken);
        var containerClient = client.GetBlobContainerClient(projectName);

        if (!await containerClient.ExistsAsync(cancellationToken))
        {
            throw new HttpException(404, "project not found.");
        }

        return containerClient;
    }

    private async Task<BlobContainerClient> GetContainerClientAsync(string projectName, CancellationToken cancellationToken = default)
    {
        var client = await ConnectAsync(cancellationToken);
        return client.GetBlobContainerClient(projectName);
    }

    private static string ExperimentCacheKey(string projectName, string experimentName) => $"{projectName}\0{experimentName}";
    private static string TagCacheKey(string projectName, string tagName) => $"{projectName}\0{tagName}";

    /// <summary>
    /// Compares Azure Storage ETags ignoring surrounding quotes so ETags returned by
    /// GetBlobsAsync (unquoted XML) match ETags returned by GetPropertiesAsync/DownloadContentAsync (quoted HTTP headers).
    /// </summary>
    private static bool ETagEquals(ETag left, ETag right)
    {
        if (left == default || right == default) return false;
        return string.Equals(
            left.ToString().Trim('"'),
            right.ToString().Trim('"'),
            StringComparison.Ordinal);
    }

    private static void TrimCacheIfNeeded<TValue>(ConcurrentDictionary<string, TValue> cache, int maxEntries)
    {
        if (cache.Count <= maxEntries) return;
        var toRemove = cache.Count - (maxEntries * 3 / 4);
        foreach (var key in cache.Keys)
        {
            if (toRemove <= 0) break;
            if (cache.TryRemove(key, out _)) toRemove--;
        }
    }

    private void InvalidateExperimentCache(string projectName, string experimentName)
    {
        var key = ExperimentCacheKey(projectName, experimentName);
        experimentCache.TryRemove(key, out _);
        experimentHeaderCache.TryRemove(key, out _);
        InvalidateProjectRequestCache(projectName);
    }

    private static void InvalidateProjectRequestCache(string projectName)
    {
        CatalogTelemetry.Current?.InvalidatePrefix($"snapshot:{projectName}\0");
        CatalogTelemetry.Current?.InvalidatePrefix($"container-props:{projectName}\0");
    }

    private async Task<ContainerSnapshot?> TryGetContainerSnapshotAsync(
        BlobContainerClient containerClient,
        CancellationToken cancellationToken)
    {
        var requestContext = CatalogTelemetry.Current;
        if (requestContext is null)
        {
            return null;
        }

        return await requestContext.GetOrAddAsync(
            $"snapshot:{containerClient.Name}\0",
            async () =>
            {
                try
                {
                    var blobs = new Dictionary<string, BlobSnapshotItem>(StringComparer.Ordinal);
                    await foreach (var blobItem in containerClient.GetBlobsAsync(
                        BlobTraits.Metadata,
                        BlobStates.None,
                        prefix: null,
                        cancellationToken: cancellationToken))
                    {
                        if (blobs.Count >= MaxSnapshotBlobs)
                        {
                            return null;
                        }
                        var props = blobItem.Properties;
                        blobs[blobItem.Name] = new BlobSnapshotItem(
                            props.ETag ?? default,
                            props.ContentLength ?? 0,
                            props.LastModified ?? DateTimeOffset.MinValue,
                            props.LeaseStatus,
                            blobItem.Metadata ?? new Dictionary<string, string>());
                    }
                    return new ContainerSnapshot(blobs);
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    throw new HttpException(404, "project not found.");
                }
            });
    }

    private async Task<BlobContainerProperties> GetProjectPropertiesAsync(
        BlobContainerClient containerClient,
        CancellationToken cancellationToken)
    {
        async Task<BlobContainerProperties> FetchAsync()
        {
            try
            {
                var response = await containerClient.GetPropertiesAsync(cancellationToken: cancellationToken);
                return response.Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                throw new HttpException(404, "project not found.");
            }
        }

        var requestContext = CatalogTelemetry.Current;
        if (requestContext is null)
        {
            return await FetchAsync();
        }

        return await requestContext.GetOrAddAsync($"container-props:{containerClient.Name}\0", FetchAsync);
    }

    private static async Task EnsureAvailableWithSnapshotAsync(
        BlobContainerClient containerClient,
        ContainerSnapshot? snapshot,
        string experimentName,
        CancellationToken cancellationToken)
    {
        if (snapshot is null)
        {
            await AppendBlobCompaction.EnsureAvailableAsync(containerClient, experimentName, cancellationToken);
            return;
        }

        if (snapshot.Blobs.ContainsKey($"{experimentName}-optimizing.jsonl"))
        {
            throw AppendBlobCompaction.Conflict();
        }

        var stateBlobName = $"{AppendBlobCompaction.StatePrefix}{experimentName}{AppendBlobCompaction.StateSuffix}";
        if (snapshot.Blobs.ContainsKey(stateBlobName))
        {
            await AppendBlobCompaction.EnsureAvailableAsync(containerClient, experimentName, cancellationToken);
        }
    }

    private static bool HasCompactionArtifacts(ContainerSnapshot snapshot, string experimentName)
    {
        if (snapshot.Blobs.ContainsKey($"{experimentName}-optimizing.jsonl")) return true;
        var stateBlobName = $"{AppendBlobCompaction.StatePrefix}{experimentName}{AppendBlobCompaction.StateSuffix}";
        return snapshot.Blobs.ContainsKey(stateBlobName);
    }

    private static void AppendMetadataFingerprint(StringBuilder sb, IDictionary<string, string> metadata)
    {
        if (metadata.Count == 0) return;
        foreach (var kv in metadata.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(';').Append(kv.Key).Append('=').Append(kv.Value);
        }
    }

    public async Task<string?> TryGetComparisonFingerprintAsync(
        string projectName,
        string experimentName,
        string includeTagsStr,
        string excludeTagsStr,
        ComparisonTarget? target,
        CancellationToken cancellationToken)
    {
        if (CatalogTelemetry.Current is null) return null;

        var containerClient = await GetContainerClientAsync(projectName, cancellationToken);
        var snapshotTask = TryGetContainerSnapshotAsync(containerClient, cancellationToken);
        var propsTask = GetProjectPropertiesAsync(containerClient, cancellationToken);
        await Task.WhenAll(snapshotTask, propsTask);

        var snapshot = snapshotTask.Result;
        if (snapshot is null) return null;

        var expBlobName = $"{experimentName}.jsonl";
        if (!snapshot.Blobs.TryGetValue(expBlobName, out var expBlob) ||
            expBlob.LeaseStatus == LeaseStatus.Locked ||
            HasCompactionArtifacts(snapshot, experimentName))
        {
            return null;
        }

        var sb = new StringBuilder(256);
        sb.Append(projectName).Append('|').Append(experimentName).Append('|').Append(expBlob.ETag.ToString());
        AppendMetadataFingerprint(sb, expBlob.Metadata);

        sb.Append("|m:");
        if (snapshot.Blobs.TryGetValue("metric_definitions.json", out var metricsBlob))
        {
            sb.Append(metricsBlob.ETag.ToString());
        }

        sb.Append("|b:");
        if (propsTask.Result.Metadata.TryGetValue("baseline", out var baselineExpName) && !string.IsNullOrEmpty(baselineExpName))
        {
            var baseBlobName = $"{baselineExpName}.jsonl";
            if (!snapshot.Blobs.TryGetValue(baseBlobName, out var baseBlob) ||
                baseBlob.LeaseStatus == LeaseStatus.Locked ||
                HasCompactionArtifacts(snapshot, baselineExpName))
            {
                return null;
            }
            sb.Append(baselineExpName).Append('=').Append(baseBlob.ETag.ToString());
            AppendMetadataFingerprint(sb, baseBlob.Metadata);
        }

        var includeTags = includeTagsStr.AsArray(() => [])!;
        var excludeTags = excludeTagsStr.AsArray(() => [])!;
        if (includeTags.Length > 0 || excludeTags.Length > 0)
        {
            sb.Append("|ti:");
            foreach (var t in includeTags)
            {
                sb.Append(t).Append('=');
                if (snapshot.Blobs.TryGetValue($"tag_{t}.json", out var tb)) sb.Append(tb.ETag.ToString());
                sb.Append(',');
            }
            sb.Append("|te:");
            foreach (var t in excludeTags)
            {
                sb.Append(t).Append('=');
                if (snapshot.Blobs.TryGetValue($"tag_{t}.json", out var tb)) sb.Append(tb.ETag.ToString());
                sb.Append(',');
            }
        }

        if (target is not null)
        {
            ContainerSnapshot? targetSnapshot = snapshot;
            if (!string.Equals(target.Project, projectName, StringComparison.Ordinal))
            {
                var targetContainer = await GetContainerClientAsync(target.Project, cancellationToken);
                targetSnapshot = await TryGetContainerSnapshotAsync(targetContainer, cancellationToken);
                if (targetSnapshot is null) return null;
            }
            var targetBlobName = $"{target.Experiment}.jsonl";
            if (!targetSnapshot.Blobs.TryGetValue(targetBlobName, out var targetBlob) ||
                targetBlob.LeaseStatus == LeaseStatus.Locked ||
                HasCompactionArtifacts(targetSnapshot, target.Experiment))
            {
                return null;
            }
            sb.Append("|tg:").Append(target.Project).Append('/').Append(target.Experiment).Append('/').Append(target.Set)
              .Append('=').Append(targetBlob.ETag.ToString());
            AppendMetadataFingerprint(sb, targetBlob.Metadata);
        }

        return sb.ToString();
    }

    public void Dispose()
    {
        connectLock.Dispose();
        projectMetadataLock.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Validates an Azure blob container name per Azure naming rules.
    /// Rules: 3-63 chars, lowercase letters/numbers/hyphens, starts with letter or number,
    /// no consecutive hyphens, cannot end with hyphen.
    /// </summary>
    public static bool TryValidateAzureContainerName(string? containerName, out string? errorMessage)
    {
        if (string.IsNullOrEmpty(containerName))
        {
            errorMessage = "container name cannot be null or empty.";
            return false;
        }

        if (containerName.Length < 3 || containerName.Length > 63)
        {
            errorMessage = $"container name '{containerName}' must be between 3 and 63 characters.";
            return false;
        }

        if (!char.IsLetterOrDigit(containerName[0]))
        {
            errorMessage = $"container name '{containerName}' must start with a letter or number.";
            return false;
        }

        if (containerName.EndsWith('-'))
        {
            errorMessage = $"container name '{containerName}' cannot end with a hyphen.";
            return false;
        }

        for (int i = 0; i < containerName.Length; i++)
        {
            char c = containerName[i];
            if (!char.IsLower(c) && !char.IsDigit(c) && c != '-')
            {
                errorMessage = $"container name '{containerName}' contains invalid character '{c}'. Only lowercase letters, numbers, and hyphens are allowed.";
                return false;
            }

            if (c == '-' && i > 0 && containerName[i - 1] == '-')
            {
                errorMessage = $"container name '{containerName}' cannot have consecutive hyphens.";
                return false;
            }
        }

        errorMessage = null;
        return true;
    }

    /// <summary>
    /// Validates an Azure blob name per Azure naming rules.
    /// Rules: 1-1024 chars, cannot end with dot or forward slash.
    /// </summary>
    public static bool TryValidateAzureBlobName(string? blobName, out string? errorMessage)
    {
        if (string.IsNullOrEmpty(blobName))
        {
            errorMessage = "blob name cannot be null or empty.";
            return false;
        }

        if (blobName.Length > 1024)
        {
            errorMessage = $"blob name must be 1024 characters or fewer (was {blobName.Length}).";
            return false;
        }

        if (blobName.EndsWith('.') || blobName.EndsWith('/'))
        {
            errorMessage = $"blob name '{blobName}' cannot end with a dot or forward slash.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    public bool TryValidProjectName(string? projectName, out string? errorMessage)
    {
        if (!TryValidateAzureContainerName(projectName, out var containerError))
        {
            errorMessage = "the project name must be a valid Azure container name; " + containerError;
            return false;
        }

        errorMessage = null;
        return true;
    }

    public bool TryValidExperimentName(string? experimentName, out string? errorMessage)
    {
        if (!TryValidateAzureBlobName(experimentName, out var blobError))
        {
            errorMessage = "the experiment name must be a valid Azure blob name; " + blobError;
            return false;
        }

        errorMessage = null;
        return true;
    }

    public async Task<IList<Project>> GetProjectsAsync(CancellationToken cancellationToken = default)
    {
        var client = await this.ConnectAsync(cancellationToken);
        var projects = new List<Project>();
        await foreach (var blobContainerItem in client.GetBlobContainersAsync(
            BlobContainerTraits.Metadata,
            cancellationToken: cancellationToken))
        {
            if (blobContainerItem.Properties.Metadata?.TryGetValue("exp_catalog_type", out var type) == true && type == "project")
            {
                projects.Add(ProjectFromMetadata(blobContainerItem.Name, blobContainerItem.Properties.Metadata));
            }
        }
        return projects;
    }

    public async Task<Project> GetProjectAsync(string projectName, CancellationToken cancellationToken = default)
    {
        var client = await this.ConnectAsync(cancellationToken);
        var containerClient = client.GetBlobContainerClient(projectName);
        try
        {
            var properties = await containerClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            var metadata = properties.Value.Metadata;
            if (!metadata.TryGetValue("exp_catalog_type", out var type) || type != "project")
            {
                throw new HttpException(404, "project not found.");
            }

            return ProjectFromMetadata(projectName, metadata);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new HttpException(404, "project not found.");
        }
    }

    public async Task AddProjectAsync(Project project, CancellationToken cancellationToken = default)
    {
        if (project.Emoji is not null || project.Note is not null || project.GroundTruth is not null)
        {
            throw new HttpException(400, "project metadata fields must be updated after project creation.");
        }

        var client = await this.ConnectAsync(cancellationToken);
        var containerClient = client.GetBlobContainerClient(project.Name);
        await containerClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        await UpdateProjectMetadataAsync(
            containerClient, metadata => metadata["exp_catalog_type"] = "project", cancellationToken);
    }

    public async Task<Project> SetProjectDisplayAsync(
        string projectName,
        ProjectDisplay display,
        CancellationToken cancellationToken = default)
    {
        var containerClient = await this.ConnectAsync(projectName, cancellationToken);
        await UpdateProjectMetadataAsync(
            containerClient,
            metadata =>
            {
                CardDisplayMetadata.Apply(metadata, new CardDisplay { Emoji = display.Emoji, Note = display.Note });
                CardDisplayMetadata.ApplyGroundTruth(metadata, display.GroundTruth);
            },
            cancellationToken);
        var properties = await containerClient.GetPropertiesAsync(cancellationToken: cancellationToken);
        InvalidateProjectRequestCache(projectName);
        return ProjectFromMetadata(projectName, properties.Value.Metadata);
    }

    private static Project ProjectFromMetadata(string name, IDictionary<string, string> metadata)
    {
        var display = CardDisplayMetadata.Read(metadata);
        return new Project
        {
            Name = name,
            Emoji = display.Emoji,
            Note = display.Note,
            GroundTruth = CardDisplayMetadata.ReadGroundTruth(metadata),
        };
    }

    private async Task UpdateProjectMetadataAsync(
        BlobContainerClient containerClient,
        Action<Dictionary<string, string>> update,
        CancellationToken cancellationToken)
    {
        await projectMetadataLock.WaitAsync(cancellationToken);
        try
        {
            var properties = await containerClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            var metadata = new Dictionary<string, string>(properties.Value.Metadata, StringComparer.OrdinalIgnoreCase);
            update(metadata);
            await containerClient.SetMetadataAsync(metadata, cancellationToken: cancellationToken);
        }
        finally
        {
            projectMetadataLock.Release();
        }
    }

    public async Task<IList<string>> ListTagsAsync(string projectName, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.GetContainerClientAsync(projectName, cancellationToken);
        var snapshot = await TryGetContainerSnapshotAsync(containerClient, cancellationToken);
        var tags = new List<string>();
        if (snapshot is not null)
        {
            foreach (var name in snapshot.Blobs.Keys)
            {
                if (!name.StartsWith("tag_", StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal)) continue;
                tags.Add(name[4..^5]);
            }
            return tags;
        }

        try
        {
            await foreach (var blobItem in containerClient.GetBlobsAsync(
                BlobTraits.None,
                BlobStates.None,
                prefix: "tag_",
                cancellationToken: cancellationToken))
            {
                var tag = blobItem.Name;
                if (!tag.EndsWith(".json", StringComparison.Ordinal)) continue;
                tags.Add(tag[4..^5]);
            }
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new HttpException(404, "project not found.");
        }
        return tags;
    }

    public async Task AddTagAsync(string projectName, Tag tag, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.ConnectAsync(projectName, cancellationToken);
        var blobClient = containerClient.GetBlobClient($"tag_{tag.Name}.json");
        var serializedJson = JsonConvert.SerializeObject(tag);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(serializedJson));
        var upload = await blobClient.UploadAsync(stream, overwrite: true, cancellationToken: cancellationToken);
        tagCache[TagCacheKey(projectName, tag.Name)] = new CachedBlobEntry<Tag>(upload.Value.ETag, tag);
        TrimCacheIfNeeded(tagCache, MaxCachedBlobs);
        InvalidateProjectRequestCache(projectName);
    }

    private async Task<Tag> LoadTagAsync(
        BlobContainerClient containerClient,
        string projectName,
        string tagName,
        ContainerSnapshot? snapshot,
        CancellationToken cancellationToken = default)
    {
        var blobName = $"tag_{tagName}.json";
        var cacheKey = TagCacheKey(projectName, tagName);

        if (snapshot is not null)
        {
            if (!snapshot.Blobs.TryGetValue(blobName, out var item))
            {
                logger.LogWarning("tag {tag} not found in project {project}; it will be loaded with no refs.", tagName, projectName);
                return new Tag { Name = tagName };
            }

            if (tagCache.TryGetValue(cacheKey, out var cached) && ETagEquals(cached.ETag, item.ETag))
            {
                CatalogTelemetry.RecordCacheHit("tag");
                return cached.Value;
            }
        }

        CatalogTelemetry.RecordCacheMiss("tag");
        var blobClient = containerClient.GetBlobClient(blobName);
        var response = await blobClient.DownloadContentAsync(cancellationToken);
        var serializedJson = response.Value.Content.ToString();
        var tag = JsonConvert.DeserializeObject<Tag>(serializedJson)
            ?? throw new Exception("the tag contents were not valid.");
        tagCache[cacheKey] = new CachedBlobEntry<Tag>(response.Value.Details.ETag, tag);
        TrimCacheIfNeeded(tagCache, MaxCachedBlobs);
        return tag;
    }

    public async Task<IList<Tag>> GetTagsAsync(string projectName, IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        var tagList = tags as IList<string> ?? tags.ToList();
        var containerClient = await this.GetContainerClientAsync(projectName, cancellationToken);
        var snapshot = await TryGetContainerSnapshotAsync(containerClient, cancellationToken);
        if (snapshot is null)
        {
            // Verify project exists when running outside a request snapshot
            if (!await containerClient.ExistsAsync(cancellationToken))
            {
                throw new HttpException(404, "project not found.");
            }
        }

        if (tagList.Count == 0)
        {
            return Array.Empty<Tag>();
        }

        var config = await configFactory.GetAsync(cancellationToken);
        using var concurrencyLock = new SemaphoreSlim(config.CONCURRENCY, config.CONCURRENCY);

        var tasks = tagList.Select(async tag =>
        {
            await concurrencyLock.WaitAsync(cancellationToken);
            try
            {
                return await LoadTagAsync(containerClient, projectName, tag, snapshot, cancellationToken);
            }
            catch (Azure.RequestFailedException ex) when (ex.Status == 404)
            {
                logger.LogWarning("tag {tag} not found in project {project}; it will be loaded with no refs.", tag, projectName);
                return new Tag { Name = tag };
            }
            finally
            {
                concurrencyLock.Release();
            }
        });

        return await Task.WhenAll(tasks);
    }

    public async Task AddMetricsAsync(string projectName, IList<MetricDefinition> metrics, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.ConnectAsync(projectName, cancellationToken);
        var blobClient = containerClient.GetBlobClient($"metric_definitions.json");
        var serializedJson = JsonConvert.SerializeObject(metrics);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(serializedJson));
        var upload = await blobClient.UploadAsync(stream, overwrite: true, cancellationToken: cancellationToken);
        metricsCache[projectName] = new CachedBlobEntry<List<MetricDefinition>>(upload.Value.ETag, new List<MetricDefinition>(metrics));
        TrimCacheIfNeeded(metricsCache, MaxCachedBlobs);
        InvalidateProjectRequestCache(projectName);
    }

    public async Task<IList<MetricDefinition>> GetMetricsAsync(string projectName, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.GetContainerClientAsync(projectName, cancellationToken);
        var snapshot = await TryGetContainerSnapshotAsync(containerClient, cancellationToken);

        if (snapshot is not null)
        {
            if (!snapshot.Blobs.TryGetValue("metric_definitions.json", out var item))
            {
                return new List<MetricDefinition>();
            }
            if (metricsCache.TryGetValue(projectName, out var cached) && ETagEquals(cached.ETag, item.ETag))
            {
                CatalogTelemetry.RecordCacheHit("metrics");
                return new List<MetricDefinition>(cached.Value);
            }
        }

        var blobClient = containerClient.GetBlobClient("metric_definitions.json");
        if (snapshot is null)
        {
            try
            {
                var props = await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
                if (metricsCache.TryGetValue(projectName, out var cached) && ETagEquals(cached.ETag, props.Value.ETag))
                {
                    CatalogTelemetry.RecordCacheHit("metrics");
                    return new List<MetricDefinition>(cached.Value);
                }
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                if (string.Equals(ex.ErrorCode, "ContainerNotFound", StringComparison.Ordinal))
                {
                    throw new HttpException(404, "project not found.");
                }
                if (!await containerClient.ExistsAsync(cancellationToken))
                {
                    throw new HttpException(404, "project not found.");
                }
                return new List<MetricDefinition>();
            }
        }

        CatalogTelemetry.RecordCacheMiss("metrics");
        try
        {
            var response = await blobClient.DownloadContentAsync(cancellationToken);
            var metric = JsonConvert.DeserializeObject<List<MetricDefinition>>(response.Value.Content.ToString())
                ?? throw new Exception("the metric contents were not valid.");
            metricsCache[projectName] = new CachedBlobEntry<List<MetricDefinition>>(response.Value.Details.ETag, metric);
            TrimCacheIfNeeded(metricsCache, MaxCachedBlobs);
            return new List<MetricDefinition>(metric);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return new List<MetricDefinition>();
        }
    }

    public async Task<IList<CustomLink>> GetLinksAsync(string projectName, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.GetContainerClientAsync(projectName, cancellationToken);
        var snapshot = await TryGetContainerSnapshotAsync(containerClient, cancellationToken);

        if (snapshot is not null)
        {
            if (!snapshot.Blobs.TryGetValue("links.json", out var item))
            {
                return new List<CustomLink>();
            }
            if (linksCache.TryGetValue(projectName, out var cached) && ETagEquals(cached.ETag, item.ETag))
            {
                CatalogTelemetry.RecordCacheHit("links");
                return new List<CustomLink>(cached.Value);
            }
        }

        var blobClient = containerClient.GetBlobClient("links.json");
        if (snapshot is null)
        {
            try
            {
                var props = await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
                if (linksCache.TryGetValue(projectName, out var cached) && ETagEquals(cached.ETag, props.Value.ETag))
                {
                    CatalogTelemetry.RecordCacheHit("links");
                    return new List<CustomLink>(cached.Value);
                }
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                if (string.Equals(ex.ErrorCode, "ContainerNotFound", StringComparison.Ordinal))
                {
                    throw new HttpException(404, "project not found.");
                }
                if (!await containerClient.ExistsAsync(cancellationToken))
                {
                    throw new HttpException(404, "project not found.");
                }
                return new List<CustomLink>();
            }
        }

        CatalogTelemetry.RecordCacheMiss("links");
        try
        {
            var response = await blobClient.DownloadContentAsync(cancellationToken);
            var links = JsonConvert.DeserializeObject<List<CustomLink>>(response.Value.Content.ToString())
                ?? throw new Exception("the link contents were not valid.");
            CustomLink.ValidateDefinitions(links);
            linksCache[projectName] = new CachedBlobEntry<List<CustomLink>>(response.Value.Details.ETag, links);
            TrimCacheIfNeeded(linksCache, MaxCachedBlobs);
            return new List<CustomLink>(links);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return new List<CustomLink>();
        }
    }

    public async Task SetLinksAsync(string projectName, IList<CustomLink> links, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.ConnectAsync(projectName, cancellationToken);
        var blobClient = containerClient.GetBlobClient("links.json");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(links)));
        var upload = await blobClient.UploadAsync(stream, overwrite: true, cancellationToken: cancellationToken);
        linksCache[projectName] = new CachedBlobEntry<List<CustomLink>>(upload.Value.ETag, new List<CustomLink>(links));
        TrimCacheIfNeeded(linksCache, MaxCachedBlobs);
        InvalidateProjectRequestCache(projectName);
    }

    public async Task<IList<Experiment>> GetExperimentsAsync(string projectName, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.GetContainerClientAsync(projectName, cancellationToken);
        var snapshot = await TryGetContainerSnapshotAsync(containerClient, cancellationToken);

        var experimentBlobs = new List<(string Name, BlobSnapshotItem? Item)>();
        if (snapshot is not null)
        {
            foreach (var (blobName, item) in snapshot.Blobs)
            {
                if (!blobName.EndsWith(".jsonl", StringComparison.Ordinal)) continue;
                if (blobName.Contains("-optimizing", StringComparison.Ordinal)) continue;
                experimentBlobs.Add((blobName[..^6], item));
            }
        }
        else
        {
            var localBlobs = new Dictionary<string, BlobSnapshotItem>(StringComparer.Ordinal);
            try
            {
                await foreach (var blobItem in containerClient.GetBlobsAsync(
                    BlobTraits.Metadata,
                    BlobStates.None,
                    prefix: null,
                    cancellationToken: cancellationToken))
                {
                    var props = blobItem.Properties;
                    var item = new BlobSnapshotItem(
                        props.ETag ?? default,
                        props.ContentLength ?? 0,
                        props.LastModified ?? DateTimeOffset.MinValue,
                        props.LeaseStatus,
                        blobItem.Metadata ?? new Dictionary<string, string>());
                    localBlobs[blobItem.Name] = item;
                    if (!blobItem.Name.EndsWith(".jsonl", StringComparison.Ordinal)) continue;
                    if (blobItem.Name.Contains("-optimizing", StringComparison.Ordinal)) continue;
                    experimentBlobs.Add((blobItem.Name[..^6], item));
                }
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                throw new HttpException(404, "project not found.");
            }
            snapshot = new ContainerSnapshot(localBlobs);
        }

        var config = await configFactory.GetAsync(cancellationToken);
        using var concurrencyLock = new SemaphoreSlim(config.CONCURRENCY, config.CONCURRENCY);
        var tasks = experimentBlobs.Select(async entry =>
        {
            await concurrencyLock.WaitAsync(cancellationToken);
            try
            {
                return await LoadExperimentAsync(
                    containerClient,
                    entry.Name,
                    includeResults: false,
                    snapshot: snapshot,
                    cancellationToken: cancellationToken);
            }
            finally
            {
                concurrencyLock.Release();
            }
        });

        return await Task.WhenAll(tasks);
    }

    public async Task AddExperimentAsync(string projectName, Experiment experiment, CancellationToken cancellationToken = default)
    {
        if (experiment.Emoji is not null || experiment.Note is not null)
        {
            throw new HttpException(400, "experiment display fields must be updated using the display endpoint.");
        }

        var containerClient = await this.ConnectAsync(projectName, cancellationToken);
        await AppendBlobCompaction.EnsureAvailableAsync(containerClient, experiment.Name, cancellationToken);
        var appendBlobClient = containerClient.GetAppendBlobClient($"{experiment.Name}.jsonl");
        var response = await appendBlobClient.ExistsAsync(cancellationToken);
        if (response.Value) throw new HttpException(409, "experiment already exists.");
        try
        {
            await appendBlobClient.CreateAsync(new AppendBlobCreateOptions
            {
                Conditions = new AppendBlobRequestConditions { IfNoneMatch = ETag.All },
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/x-ndjson" }
            }, cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.ErrorCode == "BlobAlreadyExists" ||
            AppendBlobCompaction.IsContention(exception))
        {
            throw new HttpException(409, "experiment already exists or is being optimized.");
        }
        var serializedJson = JsonConvert.SerializeObject(experiment);
        using var memoryStream = new MemoryStream(Encoding.UTF8.GetBytes(serializedJson + "\n"));
        await AppendRecordAsync(appendBlobClient, memoryStream, cancellationToken);
        InvalidateExperimentCache(projectName, experiment.Name);
    }

    public async Task<Experiment> SetExperimentDisplayAsync(
        string projectName,
        string experimentName,
        CardDisplay display,
        CancellationToken cancellationToken = default)
    {
        var containerClient = await this.ConnectAsync(projectName, cancellationToken);
        var appendBlobClient = containerClient.GetAppendBlobClient($"{experimentName}.jsonl");
        await AppendBlobCompaction.EnsureAvailableAsync(containerClient, experimentName, cancellationToken);
        if (!await appendBlobClient.ExistsAsync(cancellationToken))
        {
            throw new HttpException(404, "experiment not found.");
        }

        await UpdateExperimentMetadataAsync(
            appendBlobClient, metadata => CardDisplayMetadata.Apply(metadata, display), cancellationToken);
        InvalidateExperimentCache(projectName, experimentName);

        return await LoadExperimentAsync(containerClient, experimentName, includeResults: false, snapshot: null, cancellationToken: cancellationToken);
    }

    private static async Task UpdateExperimentMetadataAsync(
        AppendBlobClient appendBlobClient,
        Action<Dictionary<string, string>> update,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var properties = await appendBlobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            var metadata = new Dictionary<string, string>(properties.Value.Metadata, StringComparer.OrdinalIgnoreCase);
            update(metadata);
            try
            {
                await appendBlobClient.SetMetadataAsync(
                    metadata,
                    new BlobRequestConditions { IfMatch = properties.Value.ETag },
                    cancellationToken);
                return;
            }
            catch (RequestFailedException ex) when (AppendBlobCompaction.IsContention(ex) && ex.ErrorCode != "ConditionNotMet")
            {
                throw AppendBlobCompaction.Conflict();
            }
            catch (RequestFailedException ex) when (ex.Status == 412)
            {
            }
        }

        throw new HttpException(409, "experiment metadata was modified concurrently. Please try again.");
    }

    public async Task SetExperimentAsBaselineAsync(string projectName, string experimentName, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.ConnectAsync(projectName, cancellationToken);
        await UpdateProjectMetadataAsync(
            containerClient, metadata =>
            {
                metadata["exp_catalog_type"] = "project";
                metadata["baseline"] = experimentName;
            }, cancellationToken);
        InvalidateProjectRequestCache(projectName);
    }

    public async Task SetBaselineForExperiment(string projectName, string experimentName, string setName, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.ConnectAsync(projectName, cancellationToken);

        // ensure experiment is not being optimized
        await AppendBlobCompaction.EnsureAvailableAsync(containerClient, experimentName, cancellationToken);

        // set the metadata for baseline
        var appendBlobClient = containerClient.GetAppendBlobClient($"{experimentName}.jsonl");
        var response = await appendBlobClient.ExistsAsync(cancellationToken);
        if (!response.Value) throw new HttpException(404, "experiment not found.");
        if (setName != ":project")
        {
            var experiment = await LoadExperimentAsync(containerClient, experimentName, cancellationToken: cancellationToken);
            if (experiment.HiddenSets.Contains(setName))
            {
                throw new HttpException(409, "a hidden set cannot be used as an experiment baseline.");
            }
        }
        await UpdateExperimentMetadataAsync(
            appendBlobClient, metadata => metadata["baseline"] = setName, cancellationToken);
        InvalidateExperimentCache(projectName, experimentName);
    }

    private async Task AddStorageRecord(string projectName, string experimentName, string json, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.ConnectAsync(projectName, cancellationToken);

        // ensure experiment is not being optimized
        await AppendBlobCompaction.EnsureAvailableAsync(containerClient, experimentName, cancellationToken);

        // add the result to the experiment
        var appendBlobClient = containerClient.GetAppendBlobClient($"{experimentName}.jsonl");
        var response = await appendBlobClient.ExistsAsync(cancellationToken);
        if (!response.Value) throw new HttpException(404, "experiment not found.");
        using var memoryStream = new MemoryStream(Encoding.UTF8.GetBytes(json + "\n"));
        await AppendRecordAsync(appendBlobClient, memoryStream, cancellationToken);
        InvalidateExperimentCache(projectName, experimentName);
    }

    private static async Task AppendRecordAsync(
        AppendBlobClient appendBlobClient, Stream content, CancellationToken cancellationToken)
    {
        try
        {
            await appendBlobClient.AppendBlockAsync(content, cancellationToken: cancellationToken);
        }
        catch (RequestFailedException exception) when (AppendBlobCompaction.IsContention(exception))
        {
            throw AppendBlobCompaction.Conflict();
        }
    }

    public async Task AddResultAsync(string projectName, string experimentName, Result result, CancellationToken cancellationToken = default)
    {
        result.X = "R";
        var serializedJson = JsonConvert.SerializeObject(result);
        await AddStorageRecord(projectName, experimentName, serializedJson, cancellationToken);
    }

    public async Task HideSetAsync(
        string projectName,
        string experimentName,
        string setName,
        CancellationToken cancellationToken = default)
    {
        var containerClient = await ConnectAsync(projectName, cancellationToken);
        var experiment = await LoadExperimentAsync(containerClient, experimentName, cancellationToken: cancellationToken);
        if (experiment.HiddenSets.Contains(setName)) return;
        if (experiment.Results?.Any(result => result.Set == setName) != true)
        {
            throw new HttpException(404, "set not found.");
        }

        if (!string.Equals(experiment.Baseline, ":project", StringComparison.OrdinalIgnoreCase) &&
            (experiment.BaselineSet ?? experiment.FirstSet) == setName)
        {
            throw new HttpException(409, "choose a different experiment baseline before hiding this set.");
        }

        var projectProperties = await containerClient.GetPropertiesAsync(cancellationToken: cancellationToken);
        if (projectProperties.Value.Metadata.TryGetValue("baseline", out var projectBaselineName) &&
            projectBaselineName == experimentName &&
            (experiment.BaselineSet ?? experiment.LastSet) == setName)
        {
            throw new HttpException(409, "choose a different project baseline set before hiding this set.");
        }

        var record = new HiddenSetRecord { X = "X", Set = setName };
        await AddStorageRecord(projectName, experimentName, JsonConvert.SerializeObject(record), cancellationToken);
    }

    public async Task AddStatisticsAsync(string projectName, string experimentName, Statistics statistics, CancellationToken cancellationToken = default)
    {
        statistics.X = "P";
        var serializedJson = JsonConvert.SerializeObject(statistics);
        await AddStorageRecord(projectName, experimentName, serializedJson, cancellationToken);
    }

    private static void ApplyExperimentMetadata(
        Experiment experiment,
        IDictionary<string, string> metadata,
        long blobSize,
        int? blockCount,
        DateTimeOffset lastModified)
    {
        experiment.Baseline = metadata.TryGetValue("baseline", out var baseline) ? baseline : null;
        var display = CardDisplayMetadata.Read(metadata);
        experiment.Emoji = display.Emoji;
        experiment.Note = display.Note;
        experiment.Metadata = new Dictionary<string, object>
        {
            { "block_count", blockCount ?? -1 },
            { "blob_size", blobSize },
        };
        experiment.Modified = lastModified;
    }

    private async Task<Experiment> LoadExperimentAsync(
        BlobContainerClient containerClient,
        string experimentName,
        bool includeResults = true,
        ContainerSnapshot? snapshot = null,
        CancellationToken cancellationToken = default)
    {
        var projectName = containerClient.Name;
        var blobName = $"{experimentName}.jsonl";
        var cacheKey = ExperimentCacheKey(projectName, experimentName);

        await EnsureAvailableWithSnapshotAsync(containerClient, snapshot, experimentName, cancellationToken);

        ETag etag;
        IDictionary<string, string> metadata;
        long blobSize;
        int? blockCount;
        DateTimeOffset lastModified;
        var appendBlobClient = containerClient.GetAppendBlobClient(blobName);

        if (snapshot is not null)
        {
            if (!snapshot.Blobs.TryGetValue(blobName, out var blobItem))
            {
                throw new HttpException(404, "experiment not found.");
            }
            if (blobItem.LeaseStatus == LeaseStatus.Locked) throw AppendBlobCompaction.Conflict();
            etag = blobItem.ETag;
            metadata = blobItem.Metadata;
            blobSize = blobItem.ContentLength;
            blockCount = null;
            lastModified = blobItem.LastModified;
        }
        else
        {
            BlobProperties props;
            try
            {
                var properties = await appendBlobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
                props = properties.Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                if (string.Equals(ex.ErrorCode, "ContainerNotFound", StringComparison.Ordinal))
                {
                    throw new HttpException(404, "project not found.");
                }
                throw new HttpException(404, "experiment not found.");
            }
            if (props.LeaseStatus == LeaseStatus.Locked) throw AppendBlobCompaction.Conflict();
            etag = props.ETag;
            metadata = props.Metadata;
            blobSize = props.ContentLength;
            blockCount = props.BlobCommittedBlockCount;
            lastModified = props.LastModified;
        }

        if (!includeResults)
        {
            if (experimentHeaderCache.TryGetValue(cacheKey, out var cachedHeader) && ETagEquals(cachedHeader.ETag, etag))
            {
                CatalogTelemetry.RecordCacheHit("experiment_header");
                var headerExp = new Experiment
                {
                    Name = cachedHeader.Name,
                    Hypothesis = cachedHeader.Hypothesis,
                    Created = cachedHeader.Created,
                };
                ApplyExperimentMetadata(headerExp, metadata, blobSize, blockCount, lastModified);
                return headerExp;
            }
            if (experimentCache.TryGetValue(cacheKey, out var cachedFull) && ETagEquals(cachedFull.ETag, etag))
            {
                CatalogTelemetry.RecordCacheHit("experiment_header");
                var headerExp = new Experiment
                {
                    Name = cachedFull.Experiment.Name,
                    Hypothesis = cachedFull.Experiment.Hypothesis,
                    Created = cachedFull.Experiment.Created,
                };
                experimentHeaderCache[cacheKey] = new CachedHeaderEntry(etag, headerExp.Name, headerExp.Hypothesis, headerExp.Created);
                TrimCacheIfNeeded(experimentHeaderCache, MaxCachedHeaders);
                ApplyExperimentMetadata(headerExp, metadata, blobSize, blockCount ?? cachedFull.BlockCount, lastModified);
                return headerExp;
            }

            CatalogTelemetry.RecordCacheMiss("experiment_header");
            await using var headerStream = await GetExperimentContentStreamAsync(
                appendBlobClient, projectName, blobName, etag, includeResults: false, cancellationToken);
            var headerBytes = ExperimentJsonlParser.ReadAllBytes(headerStream);
            var experimentHeader = ExperimentJsonlParser.ParseHeaderOnly(headerBytes);
            experimentHeaderCache[cacheKey] = new CachedHeaderEntry(
                etag, experimentHeader.Name, experimentHeader.Hypothesis, experimentHeader.Created);
            TrimCacheIfNeeded(experimentHeaderCache, MaxCachedHeaders);
            ApplyExperimentMetadata(experimentHeader, metadata, blobSize, blockCount, lastModified);
            return experimentHeader;
        }

        if (experimentCache.TryGetValue(cacheKey, out var cachedEntry) && ETagEquals(cachedEntry.ETag, etag))
        {
            CatalogTelemetry.RecordCacheHit("experiment");
            var clone = cachedEntry.Experiment.CloneShallow();
            ApplyExperimentMetadata(clone, metadata, blobSize, blockCount ?? cachedEntry.BlockCount, lastModified);
            return clone;
        }

        CatalogTelemetry.RecordCacheMiss("experiment");
        await using var contentStream = await GetExperimentContentStreamAsync(
            appendBlobClient, projectName, blobName, etag, includeResults: true, cancellationToken);
        var rawBytes = ExperimentJsonlParser.ReadAllBytes(contentStream);
        var parsed = ExperimentJsonlParser.ParseFull(rawBytes);

        var retainedRaw = rawBytes.Length <= MaxCachedRawBytesPerExperiment ? rawBytes : null;
        experimentCache[cacheKey] = new CachedExperimentEntry(
            etag, parsed, retainedRaw, blobSize, blockCount, lastModified);
        TrimCacheIfNeeded(experimentCache, MaxCachedExperiments);

        experimentHeaderCache[cacheKey] = new CachedHeaderEntry(etag, parsed.Name, parsed.Hypothesis, parsed.Created);
        TrimCacheIfNeeded(experimentHeaderCache, MaxCachedHeaders);

        var result = parsed.CloneShallow();
        ApplyExperimentMetadata(result, metadata, blobSize, blockCount, lastModified);
        return result;
    }

    private async Task<Stream> GetExperimentContentStreamAsync(
        AppendBlobClient appendBlobClient,
        string containerName,
        string blobName,
        ETag etag,
        bool includeResults,
        CancellationToken cancellationToken)
    {
        // get configuration
        var config = await configFactory.GetAsync(cancellationToken);

        // try to use cached file if cache folder is configured
        // NOTE: if we don't include results, we just pull from the blob directly
        if (includeResults && !string.IsNullOrEmpty(config.AZURE_STORAGE_CACHE_FOLDER))
        {
            //var sanitizedETag = etag.ToString().Trim('"').Replace("0x", "");
            var sanitizedETag = etag.ToString().Trim('"');
            var blobNameWithoutExt = Path.GetFileNameWithoutExtension(blobName);
            var blobExt = Path.GetExtension(blobName);
            var cachedFileTemplate = Path.Combine(config.AZURE_STORAGE_CACHE_FOLDER, $"{containerName}_{blobNameWithoutExt}_");
            var cachedFilePath = Path.Combine(config.AZURE_STORAGE_CACHE_FOLDER, $"{containerName}_{blobNameWithoutExt}_{sanitizedETag}{blobExt}");
            try
            {
                if (TryGetCachedFileStream(cachedFilePath, out var cachedStream))
                {
                    return cachedStream;
                }
                return await DownloadAndCacheBlobAsync(appendBlobClient, cachedFileTemplate, cachedFilePath, etag, cancellationToken);
            }
            catch (IOException ex)
            {
                // cache file may have been deleted by maintenance or another process, fall back to blob
                logger.LogWarning(ex, "cache contention detected for {file}, falling back to blob download.", cachedFilePath);
            }
        }

        // no cache folder configured (or cache failed), download directly to memory
        return await DownloadToMemoryAsync(appendBlobClient, includeResults, etag, cancellationToken);
    }

    private bool TryGetCachedFileStream(
        string cachedFilePath,
        out Stream stream)
    {
        stream = Stream.Null;

        if (!File.Exists(cachedFilePath))
        {
            logger.LogDebug("no cached file found for {file}, downloading from blob.", cachedFilePath);
            return false;
        }

        logger.LogDebug("using cached file for {file}.", cachedFilePath);

        // read entire file into memory for consistent, fast performance
        // NOTE: this avoids slow line-by-line disk I/O and OS file cache variability
        // NOTE: this may throw IOException if file is deleted between exists check and read (contention)
        var fileBytes = File.ReadAllBytes(cachedFilePath);
        stream = new MemoryStream(fileBytes, writable: false);
        return true;
    }

    private async Task<Stream> DownloadToMemoryAsync(
        AppendBlobClient appendBlobClient,
        bool includeResults,
        ETag etag,
        CancellationToken cancellationToken)
    {
        HttpRange range = includeResults ? default : new HttpRange(0, 4096);
        var memoryStream = new MemoryStream();
        try
        {
            var response = await appendBlobClient.DownloadStreamingAsync(new BlobDownloadOptions
            {
                Range = range,
                Conditions = new BlobRequestConditions { IfMatch = etag },
            }, cancellationToken);
            await using var content = response.Value.Content;
            await content.CopyToAsync(memoryStream, cancellationToken);
            memoryStream.Position = 0;
            return memoryStream;
        }
        catch (RequestFailedException exception) when (AppendBlobCompaction.IsContention(exception))
        {
            memoryStream.Dispose();
            throw AppendBlobCompaction.Conflict();
        }
        catch
        {
            memoryStream.Dispose();
            throw;
        }
    }

    private async Task<Stream> DownloadAndCacheBlobAsync(
        AppendBlobClient appendBlobClient,
        string cachedFileTemplate,
        string cachedFilePath,
        ETag etag,
        CancellationToken cancellationToken)
    {
        // Buffer a conditioned complete read before publishing a cache entry.
        // A failed range read must never leave a partial file under a valid ETag.
        await using var content = await DownloadToMemoryAsync(appendBlobClient, true, etag, cancellationToken);

        // ensure cache folder exists
        var cacheFolder = Path.GetDirectoryName(cachedFilePath);
        if (!string.IsNullOrEmpty(cacheFolder) && !Directory.Exists(cacheFolder))
        {
            Directory.CreateDirectory(cacheFolder);
        }

        // delete old cached files for this blob (different ETags)
        if (!string.IsNullOrEmpty(cacheFolder))
        {
            var searchPattern = Path.GetFileName(cachedFileTemplate) + "*";
            foreach (var oldFile in Directory.EnumerateFiles(cacheFolder, searchPattern))
            {
                try
                {
                    File.Delete(oldFile);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "failed to delete old cached file: {file}", oldFile);
                }
            }
        }

        var temporaryPath = Path.Combine(cacheFolder!, "." + Path.GetFileName(cachedFilePath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var fileStream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await content.CopyToAsync(fileStream, cancellationToken);
            File.Move(temporaryPath, cachedFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }

        // read cached file into memory for consistent, fast performance
        // NOTE: this may throw IOException if file is deleted by maintenance (contention)
        var fileBytes = await File.ReadAllBytesAsync(cachedFilePath, cancellationToken);
        return new MemoryStream(fileBytes, writable: false);
    }

    public async Task CleanupCacheAsync(CancellationToken cancellationToken = default)
    {
        var config = await configFactory.GetAsync(cancellationToken);

        if (string.IsNullOrEmpty(config.AZURE_STORAGE_CACHE_FOLDER))
        {
            return;
        }

        if (!Directory.Exists(config.AZURE_STORAGE_CACHE_FOLDER))
        {
            return;
        }

        var maxAge = TimeSpan.FromHours(config.AZURE_STORAGE_CACHE_MAX_AGE_IN_HOURS);
        var cutoffTime = DateTime.UtcNow - maxAge;
        var deletedCount = 0;

        await Task.Run(() =>
        {
            foreach (var file in Directory.EnumerateFiles(config.AZURE_STORAGE_CACHE_FOLDER, "*", SearchOption.TopDirectoryOnly))
            {
                if (cancellationToken.IsCancellationRequested) break;

                try
                {
                    var fileInfo = new FileInfo(file);
                    if (fileInfo.LastWriteTimeUtc < cutoffTime)
                    {
                        fileInfo.Delete();
                        deletedCount++;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "failed to delete cached file: {File}", file);
                }
            }
        }, cancellationToken);

        if (deletedCount > 0)
        {
            logger.LogInformation("cleaned up {c} cached files older than {h} hours", deletedCount, config.AZURE_STORAGE_CACHE_MAX_AGE_IN_HOURS);
        }
    }

    public async Task<Experiment> GetProjectBaselineAsync(string projectName, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.GetContainerClientAsync(projectName, cancellationToken);
        var snapshotTask = TryGetContainerSnapshotAsync(containerClient, cancellationToken);
        var propertiesTask = GetProjectPropertiesAsync(containerClient, cancellationToken);
        await Task.WhenAll(snapshotTask, propertiesTask);

        // identify the baseline experiment
        var properties = propertiesTask.Result;
        if (!properties.Metadata.TryGetValue("baseline", out var baselineExperimentName))
        {
            throw new HttpException(404, "no baseline experiment has been identified.");
        }

        // load the baseline experiment
        var experiment = await LoadExperimentAsync(
            containerClient,
            baselineExperimentName,
            includeResults: true,
            snapshot: snapshotTask.Result,
            cancellationToken: cancellationToken);
        return experiment;
    }

    public async Task<Experiment> GetExperimentAsync(string projectName, string experimentName, bool includeResults = true, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.GetContainerClientAsync(projectName, cancellationToken);
        var snapshot = await TryGetContainerSnapshotAsync(containerClient, cancellationToken);
        if (snapshot is null && !await containerClient.ExistsAsync(cancellationToken))
        {
            throw new HttpException(404, "project not found.");
        }
        var experiment = await LoadExperimentAsync(containerClient, experimentName, includeResults, snapshot, cancellationToken);
        return experiment;
    }

    public async Task OptimizeExperimentAsync(string projectName, string experimentName, CancellationToken cancellationToken = default)
    {
        try
        {
            logger.LogDebug("attempting to optimize project {p}, experiment {e}...", projectName, experimentName);

            var containerClient = await this.ConnectAsync(projectName, cancellationToken);
            await using var ownership = await BlobCompactionOwnership.AcquireAsync(await ConnectAsync(cancellationToken), logger, cancellationToken);
            await new AppendBlobCompaction(logger, ownership).RunAsync(containerClient, experimentName, recoveryOnly: false, ownership.Token);
            InvalidateExperimentCache(projectName, experimentName);

            logger.LogDebug("successfully optimized project {p}, experiment {e}.", projectName, experimentName);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "error optimizing project {p}, experiment {e}...", projectName, experimentName);
            throw;
        }
    }

    public async Task<Stream> DownloadExperimentAsync(string projectName, string experimentName, CancellationToken cancellationToken = default)
    {
        var containerClient = await this.GetContainerClientAsync(projectName, cancellationToken);
        var snapshot = await TryGetContainerSnapshotAsync(containerClient, cancellationToken);
        var blobName = $"{experimentName}.jsonl";
        var appendBlobClient = containerClient.GetAppendBlobClient(blobName);

        await EnsureAvailableWithSnapshotAsync(containerClient, snapshot, experimentName, cancellationToken);

        ETag etag;
        if (snapshot is not null)
        {
            if (!snapshot.Blobs.TryGetValue(blobName, out var blobItem))
            {
                throw new HttpException(404, "experiment not found.");
            }
            if (blobItem.LeaseStatus == LeaseStatus.Locked) throw AppendBlobCompaction.Conflict();
            etag = blobItem.ETag;
        }
        else
        {
            if (!await containerClient.ExistsAsync(cancellationToken))
            {
                throw new HttpException(404, "project not found.");
            }
            BlobProperties props;
            try
            {
                var properties = await appendBlobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
                props = properties.Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                throw new HttpException(404, "experiment not found.");
            }
            if (props.LeaseStatus == LeaseStatus.Locked) throw AppendBlobCompaction.Conflict();
            etag = props.ETag;
        }

        var cacheKey = ExperimentCacheKey(projectName, experimentName);
        if (experimentCache.TryGetValue(cacheKey, out var cached) &&
            ETagEquals(cached.ETag, etag) &&
            cached.RawBytes is not null)
        {
            CatalogTelemetry.RecordCacheHit("experiment_raw");
            return new MemoryStream(cached.RawBytes, writable: false);
        }

        CatalogTelemetry.RecordCacheMiss("experiment_raw");
        var stream = await DownloadToMemoryAsync(appendBlobClient, true, etag, cancellationToken);
        var bytes = ExperimentJsonlParser.ReadAllBytes(stream);
        stream.Dispose();

        if (bytes.Length <= MaxCachedRawBytesPerExperiment &&
            experimentCache.TryGetValue(cacheKey, out var existing) &&
            ETagEquals(existing.ETag, etag) &&
            existing.RawBytes is null)
        {
            experimentCache[cacheKey] = existing with { RawBytes = bytes };
        }

        return new MemoryStream(bytes, writable: false);
    }

    public async Task RecoverCompactionsAsync(CancellationToken cancellationToken = default)
    {
        await using var ownership = await BlobCompactionOwnership.AcquireAsync(await ConnectAsync(cancellationToken), logger, cancellationToken);
        await RecoverCompactionsAsync(ownership);
    }

    private async Task RecoverCompactionsAsync(BlobCompactionOwnership ownership)
    {
        using var activity = new Activity("catalog.compaction.recovery").Start();
        var runId = Guid.NewGuid().ToString("N");
        var cancellationToken = ownership.Token;
        var compaction = new AppendBlobCompaction(logger, ownership);
        var projects = await GetProjectsAsync(cancellationToken);
        foreach (var project in projects.Shuffle())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var container = await ConnectAsync(project.Name, cancellationToken);
                await RecoverProjectCompactionsAsync(container, compaction, runId, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OperationCanceledException)
            {
                logger.LogError(exception,
                    "event_name=compaction.recovery_project_failed run_id={run_id} trace_id={trace_id} project={project}",
                    runId, Activity.Current?.TraceId.ToString(), project.Name);
            }
        }
    }

    private async Task RecoverProjectCompactionsAsync(
        BlobContainerClient container, AppendBlobCompaction compaction, string runId, CancellationToken cancellationToken)
    {
        var experiments = new List<string>();
        await foreach (var blob in container.GetBlobsAsync(
            BlobTraits.None, BlobStates.None, AppendBlobCompaction.StatePrefix, cancellationToken))
        {
            if (blob.Name.EndsWith(AppendBlobCompaction.StateSuffix, StringComparison.Ordinal))
                experiments.Add(blob.Name[AppendBlobCompaction.StatePrefix.Length..^AppendBlobCompaction.StateSuffix.Length]);
        }
        foreach (var experiment in experiments.Shuffle())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await compaction.RunAsync(container, experiment, recoveryOnly: true, cancellationToken);
            }
            catch (HttpException exception) when (!cancellationToken.IsCancellationRequested && exception.StatusCode == 409)
            {
                logger.LogInformation("event_name=compaction.recovery_waiting project={project} experiment={experiment}",
                    container.Name, experiment);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OperationCanceledException)
            {
                logger.LogError(exception,
                    "event_name=compaction.recovery_failed run_id={run_id} trace_id={trace_id} project={project} experiment={experiment}",
                    runId, Activity.Current?.TraceId.ToString(), container.Name, experiment);
            }
        }
        await compaction.CleanupOrphansAsync(container, cancellationToken);
    }

    private async Task<bool> ShouldBlobBeOptimizedAsync(string projectName, Experiment experiment, CancellationToken cancellationToken)
    {
        if (experiment.Metadata is null || !experiment.Modified.HasValue) return false;
        var minSinceLastModified = (DateTimeOffset.UtcNow - experiment.Modified.Value).TotalMinutes;
        var config = await configFactory.GetAsync(cancellationToken);
        if (minSinceLastModified < config.MINUTES_TO_BE_IDLE) return false;

        var blockCount = (int)experiment.Metadata["block_count"];
        var blobSize = (long)experiment.Metadata["blob_size"];
        if (blockCount < 0)
        {
            var container = await GetContainerClientAsync(projectName, cancellationToken);
            var appendBlobClient = container.GetAppendBlobClient($"{experiment.Name}.jsonl");
            var props = await appendBlobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            blockCount = props.Value.BlobCommittedBlockCount;
            blobSize = props.Value.ContentLength;
            experiment.Metadata["block_count"] = blockCount;
            experiment.Metadata["blob_size"] = blobSize;
        }

        logger.LogDebug(
            "experiment {e} had a block count of {x}, size of {y}, and was last modified {z} min ago.",
            experiment.Name,
            blockCount,
            blobSize,
            minSinceLastModified);
        if (blockCount < 2) return false;
        if ((blobSize / blockCount) >= config.REQUIRED_BLOCK_SIZE_IN_KB_FOR_OPTIMIZE * 1024) return false;
        return true;
    }

    public async Task OptimizeAsync(CancellationToken cancellationToken = default)
    {
        using var activity = new Activity("catalog.compaction.optimization").Start();
        var runId = Guid.NewGuid().ToString("N");
        await using var ownership = await BlobCompactionOwnership.AcquireAsync(await ConnectAsync(cancellationToken), logger, cancellationToken);
        cancellationToken = ownership.Token;
        await RecoverCompactionsAsync(ownership);
        logger.LogDebug("starting optimize operation...");

        // look at each project
        logger.LogDebug("attempting to get a list of projects...");
        var projects = await this.GetProjectsAsync(cancellationToken);
        logger.LogDebug("successfully obtained a list of {x} projects.", projects.Count);
        foreach (var project in projects.Shuffle())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var experiments = await this.GetExperimentsAsync(project.Name, cancellationToken);
                foreach (var experiment in experiments.Shuffle())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (!await this.ShouldBlobBeOptimizedAsync(project.Name, experiment, cancellationToken)) continue;
                        var container = await ConnectAsync(project.Name, cancellationToken);
                        await new AppendBlobCompaction(logger, ownership).RunAsync(container, experiment.Name, recoveryOnly: false, cancellationToken);
                        InvalidateExperimentCache(project.Name, experiment.Name);
                    }
                    catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OperationCanceledException)
                    {
                        logger.LogError(exception,
                            "event_name=compaction.optimization_failed run_id={run_id} trace_id={trace_id} project={project} experiment={experiment}",
                            runId, Activity.Current?.TraceId.ToString(), project.Name, experiment.Name);
                    }
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OperationCanceledException)
            {
                logger.LogError(exception,
                    "event_name=compaction.optimization_project_failed run_id={run_id} trace_id={trace_id} project={project}",
                    runId, Activity.Current?.TraceId.ToString(), project.Name);
            }
        }

        logger.LogDebug("completed optimize operation.");
    }
}