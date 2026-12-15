using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using Catalog;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

if (args.Length != 2)
    throw new ArgumentException("Usage: dotnet run --project scripts/performance -- <baseline-url> <rewrite-url>");
var urls = args.Select(value => new Uri(value.TrimEnd('/') + "/")).ToArray();
var storage = new BlobServiceClient(Environment.GetEnvironmentVariable("BENCHMARK_STORAGE_CONNECTION_STRING")
    ?? throw new InvalidOperationException("Set BENCHMARK_STORAGE_CONNECTION_STRING to an isolated local emulator."));
if (!storage.Uri.IsLoopback || urls.Any(url => !url.IsLoopback))
    throw new InvalidOperationException("This benchmark seeds data and only accepts loopback endpoints.");

const int sets = 20;
const int metrics = 50;
const int iterations = 5;
const int refs = 40;
const int samples = 7;
const string project = "pr210-benchmark";
var container = storage.GetBlobContainerClient(project);
await container.CreateIfNotExistsAsync();
await container.SetMetadataAsync(new Dictionary<string, string>
{
    ["exp_catalog_type"] = "project",
    ["baseline"] = "baseline",
});
var definitions = Enumerable.Range(0, metrics).Select(index => new MetricDefinition
{
    Name = $"metric-{index:D2}",
    Min = 0,
    Max = 1,
    AggregateFunction = AggregateFunctions.Average,
}).ToList();
await container.GetBlobClient("metric_definitions.json").UploadAsync(
    BinaryData.FromString(JsonConvert.SerializeObject(definitions)), overwrite: true);
await SeedAsync("experiment", sets);
await SeedAsync("baseline", 1);

using var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.None };
using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2) };
var prefix = $"/api/projects/{project}/experiments/experiment";
var paths = new Dictionary<string, string>
{
    ["compare"] = prefix + "/compare",
    ["compare-by-ref"] = prefix + "/sets/set-01/compare-by-ref",
    ["set-results"] = prefix + "/sets/set-01",
    ["metrics-csv"] = $"/api/analysis/projects/{project}/experiments/experiment/metrics?format=csv",
    ["download"] = prefix + "/download",
};
var measurements = new List<object>();
foreach (var (name, path) in paths)
{
    var before = await FetchAsync(urls[0], path, "identity");
    var after = await FetchAsync(urls[1], path, "identity");
    VerifyEquivalent(name, before.Body, after.Body);
    var negotiated = await FetchAsync(urls[1], path, "br;q=0.0, gzip;q=1.0");
    if (negotiated.Encoding != "gzip")
        throw new InvalidOperationException($"Compression negotiation failed for {name}: {negotiated.Encoding}");
    VerifyEquivalent(name, after.Body, negotiated.Body);

    foreach (var encoding in new[] { "identity", "gzip", "br" })
    {
        var oldSamples = new List<double>();
        var newSamples = new List<double>();
        for (var index = 0; index < samples + 2; index++)
        {
            before = await FetchAsync(urls[0], path, encoding);
            after = await FetchAsync(urls[1], path, encoding);
            VerifyEquivalent(name, before.Body, after.Body);
            if (index < 2) continue;
            oldSamples.Add(before.Milliseconds);
            newSamples.Add(after.Milliseconds);
        }
        measurements.Add(new
        {
            endpoint = name,
            requested_encoding = encoding,
            baseline_ms = oldSamples.Order().ElementAt(samples / 2),
            rewrite_ms = newSamples.Order().ElementAt(samples / 2),
            baseline_bytes = before.WireBytes,
            rewrite_bytes = after.WireBytes,
            rewrite_storage_rpcs = after.StorageRpcs,
            rewrite_storage_bytes = after.StorageBytes,
        });
    }
}
Console.WriteLine(JsonConvert.SerializeObject(new { sets, metrics, iterations, refs, samples, measurements }, Formatting.Indented));

async Task SeedAsync(string name, int setCount)
{
    var created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    var jsonl = new StringBuilder(JsonConvert.SerializeObject(
        new Experiment { Name = name, Hypothesis = "Deterministic local performance fixture", Created = created }));
    jsonl.Append('\n');
    for (var set = 0; set < setCount; set++)
        for (var reference = 0; reference < refs; reference++)
            for (var iteration = 0; iteration < iterations; iteration++)
            {
                var result = new Result
                {
                    X = "R",
                    Set = $"set-{set:D2}",
                    Ref = $"ref-{reference:D3}",
                    Created = created.AddSeconds(reference * iterations + iteration),
                    Runtime = iteration + 1,
                    GroundTruthUri = $"https://example.invalid/ground-truth/{reference}",
                    InferenceUri = $"https://example.invalid/inference/{set}/{reference}/{iteration}",
                    EvaluationUri = $"https://example.invalid/evaluation/{set}/{reference}/{iteration}",
                    Metrics = Enumerable.Range(0, metrics).ToDictionary(index => $"metric-{index:D2}",
                        index => new Metric { Value = ((set * 37 + reference * 11 + iteration * 3 + index) % 101) / 100m }),
                };
                jsonl.Append(JsonConvert.SerializeObject(result)).Append('\n');
            }
    var blob = container.GetAppendBlobClient(name + ".jsonl");
    await blob.CreateAsync();
    using var content = new MemoryStream(Encoding.UTF8.GetBytes(jsonl.ToString()));
    await blob.AppendBlockAsync(content);
}

async Task<Measurement> FetchAsync(Uri baseUrl, string path, string encoding)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl, path));
    request.Headers.TryAddWithoutValidation("Accept-Encoding", encoding);
    var watch = Stopwatch.StartNew();
    using var response = await client.SendAsync(request);
    response.EnsureSuccessStatusCode();
    var bytes = await response.Content.ReadAsByteArrayAsync();
    watch.Stop();
    var contentEncoding = response.Content.Headers.ContentEncoding.SingleOrDefault() ?? "identity";
    using var input = new MemoryStream(bytes);
    using Stream decoded = contentEncoding switch
    {
        "gzip" => new GZipStream(input, CompressionMode.Decompress),
        "br" => new BrotliStream(input, CompressionMode.Decompress),
        _ => input,
    };
    using var output = new MemoryStream();
    await decoded.CopyToAsync(output);
    return new Measurement(watch.Elapsed.TotalMilliseconds, bytes.Length, output.ToArray(), contentEncoding,
        Header("X-Catalog-Storage-Rpcs"), Header("X-Catalog-Storage-Read-Bytes"));

    long? Header(string name) => response.Headers.TryGetValues(name, out var values)
        ? long.Parse(values.Single(), System.Globalization.CultureInfo.InvariantCulture)
        : null;
}

static void VerifyEquivalent(string name, byte[] baseline, byte[] rewritten)
{
    if (name is not ("compare" or "compare-by-ref"))
    {
        if (!baseline.SequenceEqual(rewritten))
            throw new InvalidOperationException($"Response changed for {name}.");
        return;
    }
    var left = JObject.Parse(Encoding.UTF8.GetString(baseline));
    var right = JObject.Parse(Encoding.UTF8.GetString(rewritten));
    // Aggregated results use the current time; all other fields must match.
    foreach (var root in new[] { left, right })
        foreach (var result in root.Descendants().OfType<JObject>().Where(obj => obj.ContainsKey("metrics")))
            result.Remove("created");
    if (!JToken.DeepEquals(left, right))
        throw new InvalidOperationException($"Response changed for {name}.");
}

internal sealed record Measurement(double Milliseconds, int WireBytes, byte[] Body, string Encoding,
    long? StorageRpcs, long? StorageBytes);
