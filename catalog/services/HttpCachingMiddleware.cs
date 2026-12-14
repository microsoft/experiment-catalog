using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Catalog;

/// <summary>
/// Adds weak SHA-256 ETag validation, HTTP 304 Not Modified responses, and ETag-keyed
/// pre-compressed Brotli/Gzip response caching for GET/HEAD API requests.
/// Always revalidates via Cache-Control: no-cache so responses never serve stale data.
/// </summary>
public sealed class HttpCachingMiddleware(RequestDelegate next)
{
    private const int MaxBufferedBytes = 16 * 1024 * 1024;
    private const int MinCompressBytes = 256;
    private const int MaxCachedVariantSourceBytes = 4 * 1024 * 1024;
    private const int MaxCachedVariants = 64;

    private sealed class CompressedVariant
    {
        public byte[]? Brotli;
        public byte[]? Gzip;
    }

    private readonly ConcurrentDictionary<string, CompressedVariant> compressedCache = new(StringComparer.Ordinal);

    public async Task InvokeAsync(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            await next(context);
            return;
        }

        if (!context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await next(context);

            context.Response.Body = originalBody;

            if (context.Response.HasStarted)
            {
                return;
            }

            if (context.Response.StatusCode != StatusCodes.Status200OK ||
                buffer.Length == 0 ||
                buffer.Length > MaxBufferedBytes)
            {
                if (buffer.Length > 0)
                {
                    buffer.Position = 0;
                    await buffer.CopyToAsync(originalBody, context.RequestAborted);
                }
                return;
            }

            if (!context.Response.Headers.ContainsKey(HeaderNames.CacheControl))
            {
                context.Response.Headers[HeaderNames.CacheControl] = "no-cache";
            }

            var etag = context.Response.Headers.ETag.ToString();
            if (string.IsNullOrEmpty(etag))
            {
                etag = ComputeWeakETag(buffer);
                context.Response.Headers[HeaderNames.ETag] = etag;
            }

            if (IsETagMatch(context.Request.Headers.IfNoneMatch, etag))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                context.Response.Headers.Remove(HeaderNames.ContentLength);
                context.Response.Headers.Remove(HeaderNames.ContentType);
                context.Response.Headers.Remove(HeaderNames.ContentEncoding);
                return;
            }

            var segment = buffer.TryGetBuffer(out var arraySegment)
                ? arraySegment
                : new ArraySegment<byte>(buffer.ToArray());

            if (CanCompress(context, segment.Count))
            {
                AppendVaryHeader(context.Response.Headers, HeaderNames.AcceptEncoding);
                var encoding = SelectEncoding(context.Request.Headers.AcceptEncoding);
                if (encoding is not null)
                {
                    var compressed = GetOrCompress(etag, segment, encoding);
                    context.Response.Headers[HeaderNames.ContentEncoding] = encoding;
                    context.Response.ContentLength = compressed.Length;
                    if (!HttpMethods.IsHead(context.Request.Method))
                    {
                        await originalBody.WriteAsync(compressed.AsMemory(), context.RequestAborted);
                    }
                    return;
                }
            }

            if (HttpMethods.IsHead(context.Request.Method))
            {
                return;
            }

            await originalBody.WriteAsync(segment.AsMemory(), context.RequestAborted);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    private byte[] GetOrCompress(string etag, ArraySegment<byte> raw, string encoding)
    {
        if (raw.Count <= MaxCachedVariantSourceBytes)
        {
            if (compressedCache.Count > MaxCachedVariants)
            {
                var toRemove = compressedCache.Count - (MaxCachedVariants * 3 / 4);
                foreach (var key in compressedCache.Keys)
                {
                    if (toRemove <= 0) break;
                    if (compressedCache.TryRemove(key, out _)) toRemove--;
                }
            }

            var variant = compressedCache.GetOrAdd(etag, _ => new CompressedVariant());
            if (encoding == "br")
            {
                if (variant.Brotli is { } cachedBr) return cachedBr;
                var br = CompressBytes(raw, "br");
                variant.Brotli = br;
                return br;
            }
            if (encoding == "gzip")
            {
                if (variant.Gzip is { } cachedGz) return cachedGz;
                var gz = CompressBytes(raw, "gzip");
                variant.Gzip = gz;
                return gz;
            }
        }

        return CompressBytes(raw, encoding);
    }

    private static byte[] CompressBytes(ArraySegment<byte> raw, string encoding)
    {
        using var output = new MemoryStream(Math.Max(256, raw.Count / 4));
        if (encoding == "br")
        {
            using var brotli = new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true);
            brotli.Write(raw.AsSpan());
        }
        else
        {
            using var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
            gzip.Write(raw.AsSpan());
        }
        return output.ToArray();
    }

    private static bool CanCompress(HttpContext context, int length)
    {
        if (length < MinCompressBytes) return false;
        if (context.Response.Headers.ContainsKey(HeaderNames.ContentEncoding)) return false;

        var contentType = context.Response.ContentType;
        if (string.IsNullOrEmpty(contentType)) return false;
        var semi = contentType.IndexOf(';');
        var mime = (semi >= 0 ? contentType[..semi] : contentType).Trim();

        return mime.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mime.Equals("application/x-ndjson", StringComparison.OrdinalIgnoreCase)
            || mime.Equals("application/ndjson", StringComparison.OrdinalIgnoreCase)
            || mime.Equals("application/javascript", StringComparison.OrdinalIgnoreCase)
            || mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase);
    }

    private static string? SelectEncoding(Microsoft.Extensions.Primitives.StringValues acceptEncoding)
    {
        var acceptsBr = false;
        var acceptsGzip = false;
        foreach (var rawHeader in acceptEncoding)
        {
            if (string.IsNullOrWhiteSpace(rawHeader)) continue;
            var tokens = rawHeader.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (var token in tokens)
            {
                var semi = token.IndexOf(';');
                var name = (semi >= 0 ? token[..semi] : token).Trim();
                if (semi >= 0 && token[semi..].Contains("q=0", StringComparison.OrdinalIgnoreCase) &&
                    !token[semi..].Contains("q=0.", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (name.Equals("br", StringComparison.OrdinalIgnoreCase)) acceptsBr = true;
                else if (name.Equals("gzip", StringComparison.OrdinalIgnoreCase)) acceptsGzip = true;
            }
        }
        if (acceptsBr) return "br";
        if (acceptsGzip) return "gzip";
        return null;
    }

    private static void AppendVaryHeader(IHeaderDictionary headers, string value)
    {
        var existing = headers[HeaderNames.Vary].ToString();
        if (string.IsNullOrEmpty(existing))
        {
            headers[HeaderNames.Vary] = value;
            return;
        }
        if (!existing.Contains(value, StringComparison.OrdinalIgnoreCase))
        {
            headers[HeaderNames.Vary] = $"{existing}, {value}";
        }
    }

    internal static string ComputeWeakETag(MemoryStream buffer)
    {
        var span = buffer.TryGetBuffer(out var segment)
            ? segment.AsSpan()
            : buffer.ToArray().AsSpan();
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(span, hash);
        var encoded = Convert.ToBase64String(hash[..16])
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return $"W/\"{encoded}\"";
    }

    internal static bool IsETagMatch(Microsoft.Extensions.Primitives.StringValues ifNoneMatch, string currentETag)
    {
        if (ifNoneMatch.Count == 0) return false;
        var currentOpaque = StripWeakPrefix(currentETag);

        foreach (var rawHeader in ifNoneMatch)
        {
            if (string.IsNullOrWhiteSpace(rawHeader)) continue;
            var parts = rawHeader.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (var candidate in parts)
            {
                if (candidate == "*") return true;
                if (string.Equals(StripWeakPrefix(candidate), currentOpaque, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string StripWeakPrefix(string etag)
    {
        var trimmed = etag.Trim();
        if (trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[2..].Trim();
        }
        return trimmed;
    }
}
