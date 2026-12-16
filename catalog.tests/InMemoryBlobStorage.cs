using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Catalog.Tests;

internal sealed class InMemoryBlobStorage : HttpMessageHandler
{
    internal sealed class Blob
    {
        public byte[] Content = [];
        public int Blocks;
        public int Version;
        public string Type = "AppendBlob";
        public string ContentType = "application/x-ndjson";
        public Dictionary<string, string> Metadata = new(StringComparer.OrdinalIgnoreCase);
        public string? Lease;
        public string ETag => $"\"{Version}\"";
    }

    internal sealed record Request(string Method, string Name, string? Component,
        Dictionary<string, string> Headers, byte[] Body)
    {
        public string Container { get; init; } = "";
        public bool IsReset => Method == "PUT" && Component is null;
    }

    private readonly object gate = new();
    public Dictionary<string, Dictionary<string, Blob>> Containers { get; } = new(StringComparer.Ordinal)
    {
        ["project"] = new(StringComparer.Ordinal),
    };
    public Dictionary<string, Blob> Blobs => Containers["project"];
    private readonly Dictionary<string, Dictionary<string, string>> containerMetadata = new(StringComparer.Ordinal);
    public List<Request> Requests { get; } = [];
    public Func<Request, Task>? BeforeRequest { get; set; }
    public Func<Request, Task>? AfterRequest { get; set; }

    public void Seed(string name, string content, int blocks = 2, string container = "project")
    {
        Containers.TryAdd(container, new(StringComparer.Ordinal));
        Containers[container][name] = new Blob { Content = Encoding.UTF8.GetBytes(content), Blocks = blocks, Version = 1 };
    }

    public string Text(string name) => Encoding.UTF8.GetString(Blobs[name].Content);

    public void ExpireLease(string name, string container = "project")
    {
        lock (gate) Containers[container][name].Lease = null;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var uri = message.RequestUri!;
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(part => part[0], part => Uri.UnescapeDataString(part.Length == 2 ? part[1] : ""));
        var headers = message.Headers.ToDictionary(pair => pair.Key, pair => string.Join(",", pair.Value),
            StringComparer.OrdinalIgnoreCase);
        if (message.Content is not null)
        {
            foreach (var header in message.Content.Headers) headers[header.Key] = string.Join(",", header.Value);
        }
        var path = Uri.UnescapeDataString(uri.AbsolutePath).Split('/', 4);
        var name = path.ElementAtOrDefault(3) ?? "";
        var request = new Request(message.Method.Method, name, query.GetValueOrDefault("comp"), headers,
            message.Content is null ? [] : await message.Content.ReadAsByteArrayAsync(cancellationToken))
        {
            Container = path.ElementAtOrDefault(2) ?? "",
        };
        if (BeforeRequest is not null) await BeforeRequest(request);
        HttpResponseMessage response;
        lock (gate)
        {
            Requests.Add(request);
            response = Handle(request, query);
        }
        if (AfterRequest is not null) await AfterRequest(request);
        response.RequestMessage = message;
        response.Headers.TryAddWithoutValidation("x-ms-request-id", Guid.NewGuid().ToString());
        response.Headers.TryAddWithoutValidation("x-ms-version", "2025-11-05");
        return response;
    }

    private HttpResponseMessage Handle(Request request, Dictionary<string, string> query)
    {
        if (request.Name.Length == 0)
        {
            if (request.Method == "PUT" && request.Component == "metadata")
            {
                containerMetadata[request.Container] = ReadMetadata(request);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (request.Method == "PUT" && request.Component is null && query.GetValueOrDefault("restype") == "container")
            {
                Containers.TryAdd(request.Container, new(StringComparer.Ordinal));
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            if (request.Component == "list")
            {
                if (!query.ContainsKey("restype"))
                    return Xml(new XElement("EnumerationResults",
                        new XAttribute("ServiceEndpoint", "http://127.0.0.1:10000/account"),
                        new XElement("Containers", Containers.Keys.Select(container => new XElement("Container",
                            new XElement("Name", container),
                            new XElement("Properties",
                                new XElement("Last-Modified", DateTimeOffset.UtcNow.ToString("R")),
                                new XElement("Etag", "\"1\"")),
                            container == "$root" ? null :
                                new XElement("Metadata", new XElement("exp_catalog_type", "project"))))),
                        new XElement("NextMarker")));
                var blobs = Containers[request.Container].Where(pair => !query.TryGetValue("prefix", out var prefix) ||
                    pair.Key.StartsWith(prefix, StringComparison.Ordinal));
                return Xml(new XElement("EnumerationResults",
                    new XAttribute("ServiceEndpoint", "http://storage/account"),
                    new XAttribute("ContainerName", request.Container),
                    new XElement("Blobs", blobs.Select(pair => new XElement("Blob",
                        new XElement("Name", pair.Key),
                        new XElement("Properties",
                            new XElement("Last-Modified", DateTimeOffset.UtcNow.ToString("R")),
                            new XElement("Etag", pair.Value.ETag),
                            new XElement("Content-Length", pair.Value.Content.Length),
                            new XElement("BlobType", pair.Value.Type),
                            new XElement("LeaseStatus", pair.Value.Lease is null ? "unlocked" : "locked")),
                        new XElement("Metadata", pair.Value.Metadata.Select(metadata =>
                            new XElement(metadata.Key, metadata.Value)))))),
                    new XElement("NextMarker")));
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (containerMetadata.TryGetValue(request.Container, out var metadata))
            {
                foreach (var (key, value) in metadata)
                    response.Headers.TryAddWithoutValidation($"x-ms-meta-{key}", value);
            }
            return response;
        }

        var containerBlobs = Containers[request.Container];
        containerBlobs.TryGetValue(request.Name, out var blob);
        if (blob is null && request.Method is "GET" or "HEAD" or "DELETE") return Error(404, "BlobNotFound");
        var ifMatch = request.Headers.GetValueOrDefault("If-Match");
        if (ifMatch is not null && (blob is null || (ifMatch != "*" && ifMatch != blob.ETag)))
            return Error(412, "ConditionNotMet");
        if (request.Headers.GetValueOrDefault("If-None-Match") == "*" && blob is not null)
            return Error(409, "BlobAlreadyExists");

        if (request.Component == "lease")
        {
            if (blob is null) return Error(404, "BlobNotFound");
            var lease = request.Headers.GetValueOrDefault("x-ms-lease-id");
            var proposed = request.Headers.GetValueOrDefault("x-ms-proposed-lease-id") ?? Guid.NewGuid().ToString();
            switch (request.Headers["x-ms-lease-action"])
            {
                case "acquire":
                    if (blob.Lease is not null && blob.Lease != proposed) return Error(409, "LeaseAlreadyPresent");
                    blob.Lease = proposed;
                    break;
                case "renew":
                    if (blob.Lease is null || blob.Lease != lease) return Error(412, "LeaseIdMismatchWithLeaseOperation");
                    break;
                case "change":
                    if (blob.Lease is null || blob.Lease != lease) return Error(412, "LeaseIdMismatchWithLeaseOperation");
                    blob.Lease = proposed;
                    break;
                case "release":
                    if (blob.Lease is null || blob.Lease != lease) return Error(412, "LeaseIdMismatchWithLeaseOperation");
                    blob.Lease = null;
                    break;
                default: throw new InvalidOperationException("Unexpected lease action.");
            }
            var leased = Properties(blob, request.Headers["x-ms-lease-action"] == "acquire" ? 201 : 200);
            leased.Headers.TryAddWithoutValidation("x-ms-lease-id", blob.Lease ?? lease);
            return leased;
        }

        if (request.Method is "PUT" or "DELETE" && blob?.Lease is not null &&
            request.Headers.GetValueOrDefault("x-ms-lease-id") != blob.Lease)
            return Error(412, "LeaseIdMissing");
        if (request.Method is "PUT" or "DELETE" && request.Headers.ContainsKey("x-ms-lease-id") &&
            blob?.Lease != request.Headers["x-ms-lease-id"])
            return Error(412, "LeaseIdMismatchWithBlobOperation");

        if (request.IsReset)
        {
            var lease = blob?.Lease;
            var version = (blob?.Version ?? 0) + 1;
            blob = new Blob
            {
                Content = request.Body,
                Version = version,
                Lease = lease,
                Type = request.Headers.GetValueOrDefault("x-ms-blob-type") ?? "BlockBlob",
                ContentType = request.Headers.GetValueOrDefault("x-ms-blob-content-type") ?? "application/octet-stream",
                Metadata = ReadMetadata(request),
            };
            containerBlobs[request.Name] = blob;
            return Properties(blob, 201);
        }

        if (blob is null) return Error(404, "BlobNotFound");
        if (request.Method == "DELETE")
        {
            containerBlobs.Remove(request.Name);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
        if (request.Method == "HEAD") return Properties(blob);
        if (request.Component == "metadata" && request.Method == "PUT")
        {
            blob.Metadata = ReadMetadata(request);
            blob.Version++;
            return Properties(blob);
        }
        if (request.Component == "appendblock")
        {
            if (request.Body.Length == 0 || request.Body.Length > 100 * 1024 * 1024)
                return Error(413, "RequestBodyTooLarge");
            if (request.Headers.TryGetValue("x-ms-blob-condition-appendpos", out var position) &&
                long.Parse(position, CultureInfo.InvariantCulture) != blob.Content.Length)
                return Error(412, "AppendPositionConditionNotMet");
            var offset = blob.Content.Length;
            blob.Content = [.. blob.Content, .. request.Body];
            blob.Blocks++;
            blob.Version++;
            var appended = Properties(blob, 201);
            appended.Headers.TryAddWithoutValidation("x-ms-blob-append-offset", offset.ToString(CultureInfo.InvariantCulture));
            return appended;
        }
        if (request.Method == "GET")
        {
            var start = 0;
            var end = blob.Content.Length - 1;
            var range = request.Headers.GetValueOrDefault("x-ms-range") ?? request.Headers.GetValueOrDefault("Range");
            if (range is not null)
            {
                var parts = range.Replace("bytes=", "", StringComparison.Ordinal).Split('-');
                start = int.Parse(parts[0], CultureInfo.InvariantCulture);
                if (parts.Length > 1 && parts[1].Length > 0) end = Math.Min(end, int.Parse(parts[1], CultureInfo.InvariantCulture));
            }
            if (start > end && blob.Content.Length > 0) return Error(416, "InvalidRange");
            var response = Properties(blob, range is null ? 200 : 206);
            response.Content = new ByteArrayContent(blob.Content.Length == 0 ? [] : blob.Content[start..(end + 1)]);
            response.Content.Headers.TryAddWithoutValidation("Content-Type", blob.ContentType);
            if (range is not null) response.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes {start}-{end}/{blob.Content.Length}");
            return response;
        }
        throw new InvalidOperationException($"Unexpected request: {request.Method} {request.Name}?comp={request.Component}");
    }

    private static Dictionary<string, string> ReadMetadata(Request request) =>
        request.Headers.Where(pair => pair.Key.StartsWith("x-ms-meta-", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key[10..], pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    private static HttpResponseMessage Properties(Blob blob, int status = 200)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent([]) };
        response.Headers.TryAddWithoutValidation("ETag", blob.ETag);
        response.Headers.TryAddWithoutValidation("Last-Modified", DateTimeOffset.UtcNow.ToString("R"));
        response.Content.Headers.ContentLength = blob.Content.Length;
        response.Content.Headers.TryAddWithoutValidation("Last-Modified", DateTimeOffset.UtcNow.ToString("R"));
        response.Content.Headers.TryAddWithoutValidation("Content-Type", blob.ContentType);
        response.Headers.TryAddWithoutValidation("x-ms-blob-type", blob.Type);
        response.Headers.TryAddWithoutValidation("x-ms-blob-committed-block-count", blob.Blocks.ToString(CultureInfo.InvariantCulture));
        response.Headers.TryAddWithoutValidation("x-ms-lease-status", blob.Lease is null ? "unlocked" : "locked");
        response.Headers.TryAddWithoutValidation("x-ms-lease-state", blob.Lease is null ? "available" : "leased");
        foreach (var pair in blob.Metadata) response.Headers.TryAddWithoutValidation("x-ms-meta-" + pair.Key, pair.Value);
        return response;
    }

    private static HttpResponseMessage Xml(XElement element) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(element.ToString(), Encoding.UTF8, "application/xml"),
    };

    private static HttpResponseMessage Error(int status, string code)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent($"<Error><Code>{code}</Code><Message>{code}</Message></Error>",
                Encoding.UTF8, "application/xml"),
        };
        response.Headers.TryAddWithoutValidation("x-ms-error-code", code);
        return response;
    }
}
