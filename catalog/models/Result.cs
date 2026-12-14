using System;
using System.Collections.Generic;
using Azure.Storage.Blobs.Models;
using Newtonsoft.Json;

namespace Catalog;

public class Result : StorageRecord
{
    [JsonProperty("ref", NullValueHandling = NullValueHandling.Ignore)]
    [ValidName]
    public string? Ref { get; set; }

    [JsonProperty("set", NullValueHandling = NullValueHandling.Ignore)]
    [ValidName]
    public string? Set { get; set; }

    [JsonProperty("ground_truth_uri", NullValueHandling = NullValueHandling.Ignore)]
    public string? GroundTruthUri { get; set; }

    [JsonProperty("inference_uri", NullValueHandling = NullValueHandling.Ignore)]
    public string? InferenceUri { get; set; }

    [JsonProperty("evaluation_uri", NullValueHandling = NullValueHandling.Ignore)]
    public string? EvaluationUri { get; set; }

    [JsonProperty("metrics", NullValueHandling = NullValueHandling.Ignore)]
    public Dictionary<string, Metric>? Metrics { get; set; }

    [JsonProperty("annotations", NullValueHandling = NullValueHandling.Ignore)]
    public List<Annotation>? Annotations { get; set; }

    [JsonProperty("policy_results", NullValueHandling = NullValueHandling.Ignore)]
    public Dictionary<string, PolicyResult>? PolicyResults { get; set; }

    [JsonProperty("created", NullValueHandling = NullValueHandling.Ignore)]
    public DateTime Created { get; set; } = DateTime.UtcNow;

    [JsonProperty("runtime", NullValueHandling = NullValueHandling.Ignore)]
    public int? Runtime { get; set; }
}

public sealed class ChartResult
{
    [JsonProperty("ref", NullValueHandling = NullValueHandling.Ignore)]
    public string? Ref { get; set; }

    [JsonProperty("metrics", NullValueHandling = NullValueHandling.Ignore)]
    public Dictionary<string, ChartMetric>? Metrics { get; set; }

    [JsonProperty("annotations", NullValueHandling = NullValueHandling.Ignore)]
    public List<Annotation>? Annotations { get; set; }
}

public sealed class ChartMetric
{
    [JsonProperty("value", NullValueHandling = NullValueHandling.Ignore)]
    public decimal? Value { get; set; }
}