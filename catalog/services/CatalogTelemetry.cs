using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Core.Pipeline;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Catalog;

public static class CatalogTelemetry
{
    public const string MeterName = "ExperimentCatalog.Catalog";

    public static readonly Meter Meter = new(MeterName, "1.0.0");

    public static readonly Histogram<double> HttpRequestDurationMs =
        Meter.CreateHistogram<double>("catalog.http.request.duration", "ms", "HTTP request duration in milliseconds");

    public static readonly Histogram<long> HttpResponseWireBytes =
        Meter.CreateHistogram<long>("catalog.http.response.wire_bytes", "By", "HTTP response body bytes written to the wire");

    public static readonly Counter<long> StorageRpcCount =
        Meter.CreateCounter<long>("catalog.storage.rpc.count", "{call}", "Number of Azure Blob Storage HTTP RPCs");

    public static readonly Histogram<double> StorageRpcDurationMs =
        Meter.CreateHistogram<double>("catalog.storage.rpc.duration", "ms", "Azure Blob Storage HTTP RPC duration in milliseconds");

    public static readonly Counter<long> StorageReadBytes =
        Meter.CreateCounter<long>("catalog.storage.read_bytes", "By", "Bytes read from Azure Blob Storage over the wire");

    public static readonly Counter<long> StorageWriteBytes =
        Meter.CreateCounter<long>("catalog.storage.write_bytes", "By", "Bytes written to Azure Blob Storage over the wire");

    public static readonly Counter<long> CacheHits =
        Meter.CreateCounter<long>("catalog.cache.hits", "{hit}", "In-memory cache hits");

    public static readonly Counter<long> CacheMisses =
        Meter.CreateCounter<long>("catalog.cache.misses", "{miss}", "In-memory cache misses");

    private static readonly AsyncLocal<RequestTelemetryContext?> CurrentContext = new();

    public static RequestTelemetryContext? Current => CurrentContext.Value;

    public static IDisposable BeginRequestScope(RequestTelemetryContext context)
    {
        var previous = CurrentContext.Value;
        CurrentContext.Value = context;
        return new ScopeReset(previous);
    }

    public static void RecordStorageRpc(string method, int statusCode, long readBytes, long writeBytes, double durationMs)
    {
        StorageRpcCount.Add(1,
            new KeyValuePair<string, object?>("method", method),
            new KeyValuePair<string, object?>("status_code", statusCode));
        StorageRpcDurationMs.Record(durationMs,
            new KeyValuePair<string, object?>("method", method),
            new KeyValuePair<string, object?>("status_code", statusCode));

        if (readBytes > 0)
        {
            StorageReadBytes.Add(readBytes);
        }

        if (writeBytes > 0)
        {
            StorageWriteBytes.Add(writeBytes);
        }

        CurrentContext.Value?.AddStorageRpc(readBytes, writeBytes, durationMs);
    }

    public static void RecordCacheHit(string kind)
    {
        CacheHits.Add(1, new KeyValuePair<string, object?>("kind", kind));
        CurrentContext.Value?.AddCacheHit();
    }

    public static void RecordCacheMiss(string kind)
    {
        CacheMisses.Add(1, new KeyValuePair<string, object?>("kind", kind));
        CurrentContext.Value?.AddCacheMiss();
    }

    private sealed class ScopeReset(RequestTelemetryContext? previous) : IDisposable
    {
        public void Dispose() => CurrentContext.Value = previous;
    }
}

public sealed class RequestTelemetryContext
{
    private int storageRpcs;
    private long storageReadBytes;
    private long storageWriteBytes;
    private long storageDurationMicroseconds;
    private int cacheHits;
    private int cacheMisses;
    private readonly ConcurrentDictionary<string, object> requestItems = new(StringComparer.Ordinal);

    public int StorageRpcs => Volatile.Read(ref storageRpcs);
    public long StorageReadBytes => Volatile.Read(ref storageReadBytes);
    public long StorageWriteBytes => Volatile.Read(ref storageWriteBytes);
    public double StorageDurationMs => Volatile.Read(ref storageDurationMicroseconds) / 1000.0;
    public int CacheHits => Volatile.Read(ref cacheHits);
    public int CacheMisses => Volatile.Read(ref cacheMisses);

    public async Task<T> GetOrAddAsync<T>(string key, Func<Task<T>> factory)
    {
        var candidate = new Lazy<Task<T>>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        var lazy = (Lazy<Task<T>>)requestItems.GetOrAdd(key, candidate);
        if (ReferenceEquals(lazy, candidate))
            CatalogTelemetry.RecordCacheMiss("container_properties");
        else
            CatalogTelemetry.RecordCacheHit("container_properties");
        try
        {
            return await lazy.Value.ConfigureAwait(false);
        }
        catch
        {
            requestItems.TryRemove(new KeyValuePair<string, object>(key, lazy));
            throw;
        }
    }

    public void Invalidate(string key) => requestItems.TryRemove(key, out _);

    public void AddStorageRpc(long readBytes, long writeBytes, double durationMs)
    {
        Interlocked.Increment(ref storageRpcs);
        if (readBytes > 0) Interlocked.Add(ref storageReadBytes, readBytes);
        if (writeBytes > 0) Interlocked.Add(ref storageWriteBytes, writeBytes);
        var micros = (long)Math.Round(durationMs * 1000.0);
        if (micros > 0) Interlocked.Add(ref storageDurationMicroseconds, micros);
    }

    public void AddCacheHit() => Interlocked.Increment(ref cacheHits);
    public void AddCacheMiss() => Interlocked.Increment(ref cacheMisses);
}

public sealed class StorageTelemetryPolicy : HttpPipelinePolicy
{
    public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        var startedAt = Stopwatch.GetTimestamp();
        long writeBytes = GetRequestLength(message.Request);
        try
        {
            ProcessNext(message, pipeline);
        }
        finally
        {
            Record(message, startedAt, writeBytes);
        }
    }

    public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        var startedAt = Stopwatch.GetTimestamp();
        long writeBytes = GetRequestLength(message.Request);
        try
        {
            await ProcessNextAsync(message, pipeline).ConfigureAwait(false);
        }
        finally
        {
            Record(message, startedAt, writeBytes);
        }
    }

    private static long GetRequestLength(Request request)
    {
        if (request.Content is not null && request.Content.TryComputeLength(out long length) && length > 0)
        {
            return length;
        }
        return 0;
    }

    private static void Record(HttpMessage message, long startedAt, long writeBytes)
    {
        var durationMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        var status = message.HasResponse ? message.Response.Status : 0;
        long readBytes = 0;

        if (message.HasResponse && message.Request.Method != RequestMethod.Head && status != 204 && status != 304)
        {
            if (message.Response.Headers.TryGetValue("Content-Length", out var contentLengthRaw) &&
                long.TryParse(contentLengthRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var contentLength) &&
                contentLength > 0)
            {
                readBytes = contentLength;
            }
            else if (message.Response.ContentStream is { CanSeek: true } stream && stream.Length > 0)
            {
                readBytes = stream.Length;
            }
        }

        CatalogTelemetry.RecordStorageRpc(message.Request.Method.Method, status, readBytes, writeBytes, durationMs);
    }
}

public sealed class RequestTelemetryMiddleware(RequestDelegate next, ILogger<RequestTelemetryMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var startedAt = Stopwatch.GetTimestamp();
        var telemetry = new RequestTelemetryContext();
        using var scope = CatalogTelemetry.BeginRequestScope(telemetry);

        var originalBody = context.Response.Body;
        using var countingStream = new CountingWriteStream(originalBody);
        context.Response.Body = countingStream;

        context.Response.OnStarting(() =>
        {
            var totalMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            var storageMs = telemetry.StorageDurationMs;
            var headers = context.Response.Headers;

            headers["Server-Timing"] = string.Create(
                CultureInfo.InvariantCulture,
                $"total;dur={totalMs:F2}, storage;dur={storageMs:F2};desc=\"rpcs={telemetry.StorageRpcs},read={telemetry.StorageReadBytes}B\", cache;desc=\"hits={telemetry.CacheHits},misses={telemetry.CacheMisses}\"");
            headers["X-Catalog-Storage-Rpcs"] = telemetry.StorageRpcs.ToString(CultureInfo.InvariantCulture);
            headers["X-Catalog-Storage-Read-Bytes"] = telemetry.StorageReadBytes.ToString(CultureInfo.InvariantCulture);
            headers["X-Catalog-Storage-Ms"] = storageMs.ToString("F2", CultureInfo.InvariantCulture);
            headers["X-Catalog-Cache-Hits"] = telemetry.CacheHits.ToString(CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        });

        try
        {
            await next(context);
        }
        finally
        {
            context.Response.Body = originalBody;
            var totalMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            var wireBytes = countingStream.BytesWritten;
            var route = context.GetEndpoint()?.DisplayName ?? "unmatched";

            CatalogTelemetry.HttpRequestDurationMs.Record(totalMs,
                new KeyValuePair<string, object?>("method", context.Request.Method),
                new KeyValuePair<string, object?>("status_code", context.Response.StatusCode));
            CatalogTelemetry.HttpResponseWireBytes.Record(wireBytes,
                new KeyValuePair<string, object?>("method", context.Request.Method),
                new KeyValuePair<string, object?>("status_code", context.Response.StatusCode));

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    "http.request.completed method={Method} route={Route} status={Status} duration_ms={DurationMs:F2} wire_bytes={WireBytes} storage_rpcs={StorageRpcs} storage_read_bytes={StorageReadBytes} storage_ms={StorageMs:F2} cache_hits={CacheHits} cache_misses={CacheMisses}",
                    context.Request.Method,
                    route,
                    context.Response.StatusCode,
                    totalMs,
                    wireBytes,
                    telemetry.StorageRpcs,
                    telemetry.StorageReadBytes,
                    telemetry.StorageDurationMs,
                    telemetry.CacheHits,
                    telemetry.CacheMisses);
            }
        }
    }

    private sealed class CountingWriteStream(Stream inner) : Stream
    {
        private long bytesWritten;
        public long BytesWritten => Volatile.Read(ref bytesWritten);

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            if (count > 0) Interlocked.Add(ref bytesWritten, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            if (buffer.Length > 0) Interlocked.Add(ref bytesWritten, buffer.Length);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            if (count > 0) Interlocked.Add(ref bytesWritten, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (buffer.Length > 0) Interlocked.Add(ref bytesWritten, buffer.Length);
        }
    }
}
