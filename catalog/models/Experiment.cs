using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Newtonsoft.Json;

namespace Catalog;

public class Experiment()
{
    public static readonly string[] namesIndicatingClassification = ["accuracy", "precision", "recall", "f1"];

    [JsonProperty("name", Required = Required.Always)]
    [Required, ValidName, ValidExperimentName]
    public required string Name { get; set; }

    [JsonProperty("hypothesis", Required = Required.Always)]
    public required string Hypothesis { get; set; }

    [JsonProperty("results", NullValueHandling = NullValueHandling.Ignore)]
    public List<Result>? Results { get; set; }

    [JsonProperty("statistics", NullValueHandling = NullValueHandling.Ignore)]
    public List<Statistics>? Statistics { get; set; }

    [JsonProperty("baseline", NullValueHandling = NullValueHandling.Ignore)]
    [ValidName, ValidExperimentName]
    public string? Baseline { get; set; }

    [JsonProperty("annotations", NullValueHandling = NullValueHandling.Ignore)]
    public List<Annotation>? Annotations { get; set; }

    [JsonProperty("emoji", NullValueHandling = NullValueHandling.Ignore)]
    public string? Emoji { get; set; }

    [JsonProperty("note", NullValueHandling = NullValueHandling.Ignore)]
    public string? Note { get; set; }

    [JsonProperty("created", NullValueHandling = NullValueHandling.Ignore)]
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;

    [JsonProperty("modified", NullValueHandling = NullValueHandling.Ignore)]
    public DateTimeOffset? Modified { get; set; } = null;

    [JsonIgnore]
    public Dictionary<string, MetricDefinition>? MetricDefinitions { get; set; }

    [JsonIgnore]
    public List<Result>? Saved { get; set; }

    [JsonIgnore]
    public HashSet<string> HiddenSets { get; } = new(StringComparer.Ordinal);

    [JsonIgnore]
    public Dictionary<string, object>? Metadata { get; set; }

    public Experiment CloneShallow()
    {
        var copy = new Experiment
        {
            Name = this.Name,
            Hypothesis = this.Hypothesis,
            Results = this.Results,
            Statistics = this.Statistics,
            Baseline = this.Baseline,
            Annotations = this.Annotations,
            Emoji = this.Emoji,
            Note = this.Note,
            Created = this.Created,
            Modified = this.Modified,
            MetricDefinitions = this.MetricDefinitions,
            Metadata = this.Metadata is not null ? new Dictionary<string, object>(this.Metadata) : null,
        };
        foreach (var hidden in this.HiddenSets)
        {
            copy.HiddenSets.Add(hidden);
        }
        return copy;
    }

    public void ApplyStorageRecord(string line)
    {
        var result = JsonConvert.DeserializeObject<Result>(line);
        if (result is null) return;

        if (result.X == "X")
        {
            var marker = JsonConvert.DeserializeObject<HiddenSetRecord>(line);
            if (string.IsNullOrEmpty(marker?.Set))
            {
                throw new FormatException("a hidden-set record is missing its set name.");
            }
            HiddenSets.Add(marker.Set);
        }
        else if (result.X == "P")
        {
            var statistics = JsonConvert.DeserializeObject<Statistics>(line);
            if (statistics is not null) (Statistics ??= []).Add(statistics);
        }
        else
        {
            (Results ??= []).Add(result);
        }
    }

    private bool TryReduceAsCost(string key, MetricDefinition definition, List<Metric> metrics, out Metric metric)
    {
        metric = new Metric();

        if (definition.AggregateFunction == AggregateFunctions.Cost)
        {
            metric.Count = metrics.Count;
            metric.Value = metrics.Sum(x => x.Value);
            return true;
        }

        return false;
    }

    private bool TryReduceAsCount(string key, MetricDefinition definition, List<Metric> metrics, out Metric metric)
    {
        metric = new Metric();

        if (definition.AggregateFunction == AggregateFunctions.Count)
        {
            metric.Count = metrics.Count;
            metric.Value = metrics.Sum(x => x.Value);
            return true;
        }

        return false;
    }

    private bool TryReduceAsAccuracy(string key, MetricDefinition definition, List<Metric> metrics, out Metric metric)
    {
        metric = new Metric();

        if (definition.AggregateFunction == AggregateFunctions.Accuracy)
        {
            EnsureClassificationMetrics(key, metrics);
            var t = metrics.Count(x => x.Classification is not null && x.Classification.StartsWith('t'));
            var a = metrics.Count(x => x.Classification is not null);
            metric.Count = metrics.Count;
            metric.Value = t.DivBy(a);
            metric.Normalized = metric.Value;
            return true;
        }

        return false;
    }

    private bool TryReduceAsPrecision(string key, MetricDefinition definition, List<Metric> metrics, out Metric metric)
    {
        metric = new Metric();

        if (definition.AggregateFunction is AggregateFunctions.Precision or AggregateFunctions.MicroPrecision)
        {
            metric = ReduceConfusionMetric(key, metrics, AggregateFunctions.Precision);
            return true;
        }

        return false;
    }

    private bool TryReduceAsRecall(string key, MetricDefinition definition, List<Metric> metrics, out Metric metric)
    {
        metric = new Metric();

        if (definition.AggregateFunction is AggregateFunctions.Recall or AggregateFunctions.MicroRecall)
        {
            metric = ReduceConfusionMetric(key, metrics, AggregateFunctions.Recall);
            return true;
        }

        return false;
    }

    private bool TryReduceAsF1(string key, MetricDefinition definition, List<Metric> metrics, out Metric metric)
    {
        metric = new Metric();

        if (definition.AggregateFunction is AggregateFunctions.F1 or AggregateFunctions.MicroF1)
        {
            metric = ReduceConfusionMetric(key, metrics, AggregateFunctions.F1);
            return true;
        }

        return false;
    }

    private bool TryReduceAsMacro(
        string key,
        MetricDefinition definition,
        IReadOnlyCollection<Result> results,
        out Metric metric)
    {
        metric = new Metric();
        var microFunction = definition.AggregateFunction switch
        {
            AggregateFunctions.MacroPrecision => AggregateFunctions.Precision,
            AggregateFunctions.MacroRecall => AggregateFunctions.Recall,
            AggregateFunctions.MacroF1 => AggregateFunctions.F1,
            _ => (AggregateFunctions?)null,
        };
        if (microFunction is null) return false;

        var scores = results
            .Where(result =>
                !string.IsNullOrEmpty(result.Ref) &&
                result.Metrics?.ContainsKey(key) == true)
            .GroupBy(result => result.Ref)
            .Select(group => ReduceConfusionMetric(
                key,
                group.Select(result => result.Metrics![key]).ToList(),
                microFunction.Value).Value)
            .OfType<decimal>()
            .ToList();

        if (scores.Count == 0)
        {
            throw new HttpException(400, $"Metric '{key}' requires retrieval or classification values with refs.");
        }

        metric = CreateAverageSummary(definition, scores, useValueAsNormalized: true);
        return true;
    }

    private bool TryReduceAsAverageByRef(
        string key,
        MetricDefinition definition,
        IReadOnlyCollection<Result> results,
        out Metric metric)
    {
        metric = new Metric();
        if (definition.AggregateFunction != AggregateFunctions.AverageByRef) return false;

        var metricResults = results
            .Where(result =>
                !string.IsNullOrEmpty(result.Ref) &&
                result.Metrics?.ContainsKey(key) == true)
            .ToList();
        if (metricResults.Any(result => result.Metrics![key].Value is null))
        {
            throw new HttpException(400, $"AverageByRef metric '{key}' requires numeric values.");
        }

        var refAverages = metricResults
            .GroupBy(result => result.Ref)
            .Select(group => group.Average(result => result.Metrics![key].Value!.Value))
            .ToList();
        if (refAverages.Count == 0)
        {
            throw new HttpException(400, $"AverageByRef metric '{key}' requires numeric values with refs.");
        }

        metric = CreateAverageSummary(definition, refAverages, useValueAsNormalized: false);
        return true;
    }

    private static Metric CreateAverageSummary(
        MetricDefinition definition,
        List<decimal> values,
        bool useValueAsNormalized)
    {
        var average = values.Average();
        var stdDev = values.StdDev(value => value);
        var rangeMin = values.Min();
        var rangeMax = values.Max();
        decimal? normalized = useValueAsNormalized
            ? average
            : definition.TryNormalize(average, out var normalizedValue)
                ? normalizedValue
                : null;

        return new Metric
        {
            Count = values.Count,
            Value = average,
            Normalized = normalized,
            StdDev = stdDev,
            CoefficientOfVariation = average != 0 && stdDev.HasValue
                ? stdDev.Value / Math.Abs(average)
                : null,
            Range = rangeMax - rangeMin,
            RangeMin = rangeMin,
            RangeMax = rangeMax,
        };
    }

    private static Metric ReduceConfusionMetric(
        string key,
        List<Metric> metrics,
        AggregateFunctions aggregateFunction)
    {
        var counts = GetConfusionCounts(key, metrics);
        var value = aggregateFunction switch
        {
            AggregateFunctions.Precision => counts.TruePositive.DivBy(
                counts.TruePositive + counts.FalsePositive),
            AggregateFunctions.Recall => counts.TruePositive.DivBy(
                counts.TruePositive + counts.FalseNegative),
            AggregateFunctions.F1 => (2 * counts.TruePositive).DivBy(
                (2 * counts.TruePositive) + counts.FalsePositive + counts.FalseNegative),
            _ => throw new InvalidOperationException($"Unsupported confusion-matrix aggregate '{aggregateFunction}'."),
        };

        return new Metric
        {
            Count = metrics.Count,
            Value = value,
            Normalized = value,
        };
    }

    private static ConfusionCounts GetConfusionCounts(string key, List<Metric> metrics)
    {
        var usesClassification = metrics.Exists(metric => metric.Classification is not null);
        var usesRetrieval = metrics.Exists(metric => metric.Retrieval is not null);
        if (usesRetrieval &&
            (usesClassification || metrics.Exists(metric => metric.Value is not null)))
        {
            throw new HttpException(
                400,
                $"Metric '{key}' must consistently use classification or retrieval values for this aggregate.");
        }

        var counts = new ConfusionCounts();
        foreach (var metric in metrics)
        {
            if (metric.Classification is not null)
            {
                counts = metric.Classification switch
                {
                    "t+" => counts with { TruePositive = counts.TruePositive + 1 },
                    "t-" => counts with { TrueNegative = counts.TrueNegative + 1 },
                    "f+" => counts with { FalsePositive = counts.FalsePositive + 1 },
                    "f-" => counts with { FalseNegative = counts.FalseNegative + 1 },
                    _ => throw new HttpException(400, $"Metric '{key}' has an invalid classification value."),
                };
                continue;
            }

            if (!usesRetrieval) continue;
            var retrieval = metric.Retrieval!;
            var found = retrieval.Found.ToHashSet(StringComparer.Ordinal);
            var expected = retrieval.Expected.ToHashSet(StringComparer.Ordinal);
            counts = counts with
            {
                TruePositive = counts.TruePositive + found.Intersect(expected).Count(),
                FalsePositive = counts.FalsePositive + found.Except(expected).Count(),
                FalseNegative = counts.FalseNegative + expected.Except(found).Count(),
            };
        }

        return counts;
    }

    private static bool IsClassificationOrRetrieval(Metric metric) =>
        metric.Classification is not null || metric.Retrieval is not null;

    private static void EnsureClassificationMetrics(string key, List<Metric> metrics)
    {
        if (metrics.Any(metric => metric.Retrieval is not null))
        {
            throw new HttpException(400, $"Accuracy metric '{key}' requires classification values.");
        }
    }

    private readonly record struct ConfusionCounts(
        int TruePositive = 0,
        int TrueNegative = 0,
        int FalsePositive = 0,
        int FalseNegative = 0);

    private Metric ReduceAsAverage(string key, MetricDefinition definition, List<Metric> metrics)
    {
        decimal sum = 0m;
        int valueCount = 0;
        decimal rangeMin = decimal.MaxValue;
        decimal rangeMax = decimal.MinValue;

        for (int i = 0; i < metrics.Count; i++)
        {
            var value = metrics[i].Value;
            if (!value.HasValue) continue;
            var v = value.Value;
            sum += v;
            valueCount++;
            if (v < rangeMin) rangeMin = v;
            if (v > rangeMax) rangeMax = v;
        }

        decimal? average = valueCount > 0 ? sum / valueCount : null;
        var stdDev = valueCount > 0 ? metrics.StdDev(x => x.Value) : null;
        decimal? normalized = definition.TryNormalize(average, out var x) ? x : null;
        decimal? finalMin = valueCount > 0 ? rangeMin : null;
        decimal? finalMax = valueCount > 0 ? rangeMax : null;

        return new Metric
        {
            Count = metrics.Count,
            Value = average,
            Normalized = normalized,
            StdDev = stdDev,
            CoefficientOfVariation = average.HasValue && average.Value != 0 && stdDev.HasValue
                ? stdDev.Value / Math.Abs(average.Value)
                : null,
            Range = finalMin.HasValue && finalMax.HasValue ? finalMax.Value - finalMin.Value : null,
            RangeMin = finalMin,
            RangeMax = finalMax,
        };
    }

    internal static AggregateFunctions ResolveAggregateFunction(
        string key,
        IReadOnlyCollection<Metric> metrics,
        AggregateFunctions configuredFunction)
    {
        if (configuredFunction != AggregateFunctions.Default) return configuredFunction;
        if (key.Contains("cost", StringComparison.InvariantCultureIgnoreCase)) return AggregateFunctions.Cost;
        if (key.Contains("count", StringComparison.InvariantCultureIgnoreCase)) return AggregateFunctions.Count;
        if (key.Contains("accuracy", StringComparison.InvariantCultureIgnoreCase) &&
            metrics.Any(metric => metric.Classification is not null)) return AggregateFunctions.Accuracy;
        if (metrics.Any(IsClassificationOrRetrieval))
        {
            if (key.Contains("precision", StringComparison.InvariantCultureIgnoreCase)) return AggregateFunctions.Precision;
            if (key.Contains("recall", StringComparison.InvariantCultureIgnoreCase)) return AggregateFunctions.Recall;
            if (key.Contains("f1", StringComparison.InvariantCultureIgnoreCase)) return AggregateFunctions.F1;
        }
        return AggregateFunctions.Average;
    }

    private Metric Reduce(
        string key,
        List<Metric> metrics,
        IReadOnlyCollection<Result> results,
        out AggregateFunctions aggregateFunction)
    {
        Metric metric;

        var storedDefinition = this.MetricDefinitions?.GetValueOrDefault(key);
        aggregateFunction = ResolveAggregateFunction(
            key, metrics, storedDefinition?.AggregateFunction ?? AggregateFunctions.Default);
        var definition = new MetricDefinition
        {
            Name = key,
            Min = storedDefinition?.Min,
            Max = storedDefinition?.Max,
            AggregateFunction = aggregateFunction,
        };

        if (TryReduceAsMacro(key, definition, results, out metric)) return metric;
        if (TryReduceAsAverageByRef(key, definition, results, out metric)) return metric;
        if (TryReduceAsCost(key, definition, metrics, out metric)) return metric;
        if (TryReduceAsCount(key, definition, metrics, out metric)) return metric;
        if (TryReduceAsAccuracy(key, definition, metrics, out metric)) return metric;
        if (TryReduceAsPrecision(key, definition, metrics, out metric)) return metric;
        if (TryReduceAsRecall(key, definition, metrics, out metric)) return metric;
        if (TryReduceAsF1(key, definition, metrics, out metric)) return metric;
        if (metrics.Exists(metric => metric.Retrieval is not null))
        {
            throw new HttpException(400, $"Metric '{key}' has no compatible aggregate function.");
        }
        return ReduceAsAverage(key, definition, metrics);
    }

    private Result Aggregate(IEnumerable<Result> from, bool includeAnnotationsWithRef)
    {
        var source = from as IReadOnlyList<Result> ?? from.ToList();
        var result = new Result();
        DateTime first = DateTime.MaxValue;
        DateTime last = DateTime.MinValue;
        List<Annotation>? annotations = null;

        var metrics = new Dictionary<string, List<Metric>>(StringComparer.Ordinal);
        var metricRefs = new Dictionary<string, List<(Metric Metric, string Ref)>>(StringComparer.Ordinal);
        for (int i = 0; i < source.Count; i++)
        {
            var r = source[i];
            if (r.Annotations is not null && r.Annotations.Count > 0
                && (includeAnnotationsWithRef || string.IsNullOrEmpty(r.Ref)))
            {
                annotations ??= new List<Annotation>();
                annotations.AddRange(r.Annotations);
            }
            if (r.Metrics is null || r.Metrics.Count == 0) continue;
            var hasRef = !string.IsNullOrEmpty(r.Ref);
            foreach (var (key, metric) in r.Metrics)
            {
                if (!metrics.TryGetValue(key, out var list))
                {
                    list = new List<Metric>();
                    metrics[key] = list;
                }
                list.Add(metric);
                if (hasRef)
                {
                    if (!metricRefs.TryGetValue(key, out var refList))
                    {
                        refList = new List<(Metric, string)>();
                        metricRefs[key] = refList;
                    }
                    refList.Add((metric, r.Ref!));
                }
            }
            if (r.Created < first) first = r.Created;
            if (r.Created > last) last = r.Created;
        }

        var reducedMetrics = new Dictionary<string, Metric>(metrics.Count, StringComparer.Ordinal);
        var distinctRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, list) in metrics)
        {
            var metric = this.Reduce(key, list, source, out var aggregateFunction);
            metric.AggregateFunction = aggregateFunction;
            distinctRefs.Clear();
            if (metricRefs.TryGetValue(key, out var refEntries))
            {
                for (int i = 0; i < refEntries.Count; i++)
                {
                    var entry = refEntries[i];
                    if (ContributesToAggregate(entry.Metric, aggregateFunction))
                    {
                        distinctRefs.Add(entry.Ref);
                    }
                }
            }
            metric.UniqueRefs = distinctRefs.Count;
            reducedMetrics[key] = metric;
        }

        result.Metrics = reducedMetrics;
        if (annotations is { Count: > 0 })
        {
            result.Annotations = annotations;
        }
        result.Created = last != DateTime.MinValue ? last : DateTime.UnixEpoch;
        result.Runtime = (int)(last - first).TotalSeconds;
        return result;
    }

    private static bool ContributesToAggregate(
        Metric metric,
        AggregateFunctions aggregateFunction) =>
        aggregateFunction switch
        {
            AggregateFunctions.Accuracy => metric.Classification is not null,
            AggregateFunctions.Precision or
            AggregateFunctions.Recall or
            AggregateFunctions.F1 or
            AggregateFunctions.MicroPrecision or
            AggregateFunctions.MicroRecall or
            AggregateFunctions.MicroF1 or
            AggregateFunctions.MacroPrecision or
            AggregateFunctions.MacroRecall or
            AggregateFunctions.MacroF1 =>
                metric.Classification is not null || metric.Retrieval is not null,
            _ => true,
        };

    internal Result AggregatePreFilteredSet(string set, IReadOnlyList<Result> setResults)
    {
        var result = this.Aggregate(setResults, false);
        result.Set = set;
        return result;
    }

    internal IDictionary<string, Result> AggregatePreFilteredSetByRef(string set, IReadOnlyList<Result> setResults)
    {
        var byRef = new Dictionary<string, List<Result>>(StringComparer.Ordinal);
        for (int i = 0; i < setResults.Count; i++)
        {
            var r = setResults[i];
            if (string.IsNullOrEmpty(r.Ref)) continue;
            if (!byRef.TryGetValue(r.Ref, out var group))
            {
                group = new List<Result>(4);
                byRef[r.Ref] = group;
            }
            group.Add(r);
        }

        var output = new Dictionary<string, Result>(byRef.Count, StringComparer.Ordinal);
        foreach (var (refKey, group) in byRef)
        {
            var result = this.Aggregate(group, true);
            result.Ref = refKey;
            result.Set = set;
            output.Add(refKey, result);
        }

        return output;
    }

    public Result? AggregateSet(string? set, IEnumerable<Result>? results = null)
    {
        if (string.IsNullOrEmpty(set)) return null;
        results ??= this.Results;
        if (results is null) return null;

        var filtered = results.Where(x => x.Set == set).ToList();
        return AggregatePreFilteredSet(set, filtered);
    }

    public IDictionary<string, Result>? AggregateSetByRef(string? set, IEnumerable<Result>? results = null)
    {
        if (string.IsNullOrEmpty(set)) return null;
        results ??= this.Results;
        if (results is null) return null;

        var filtered = results.Where(x => x.Set == set && !string.IsNullOrEmpty(x.Ref)).ToList();
        return AggregatePreFilteredSetByRef(set, filtered);
    }

    public IEnumerable<Result> AggregateAllSets(IEnumerable<Result>? results = null)
    {
        var output = new List<Result>();
        results ??= this.Results;
        if (results is null) return output;

        var bySet = new Dictionary<string, List<Result>>(StringComparer.Ordinal);
        foreach (var r in results)
        {
            if (string.IsNullOrEmpty(r.Set) || HiddenSets.Contains(r.Set)) continue;
            if (!bySet.TryGetValue(r.Set, out var list))
            {
                list = new List<Result>();
                bySet[r.Set] = list;
            }
            list.Add(r);
        }

        foreach (var set in this.Sets)
        {
            var setResults = bySet.TryGetValue(set, out var list) ? (IReadOnlyList<Result>)list : Array.Empty<Result>();
            output.Add(AggregatePreFilteredSet(set, setResults));
        }

        return output;
    }

    public IEnumerable<Result>? AggregateSetByEachResult(string? set, IEnumerable<Result>? results = null)
    {
        return AggregateSetByEachResultCore(set, results, mutateInPlace: true);
    }

    /// <summary>
    /// Returns reduced copies of matching iteration results without mutating the underlying cached results.
    /// </summary>
    internal IEnumerable<Result>? AggregateSetByEachResultReadOnly(string? set, IEnumerable<Result>? results = null)
    {
        return AggregateSetByEachResultCore(set, results, mutateInPlace: false);
    }

    private IEnumerable<Result>? AggregateSetByEachResultCore(string? set, IEnumerable<Result>? results, bool mutateInPlace)
    {
        if (string.IsNullOrEmpty(set)) return null;
        results ??= this.Results;
        if (results is null) return null;

        var output = new List<Result>();
        var singleMetric = new List<Metric>(1) { null! };
        var singleResult = new List<Result>(1) { null! };

        foreach (var result in results)
        {
            if (result.Set != set) continue;

            if (mutateInPlace)
            {
                if (result.Metrics is not null)
                {
                    singleResult[0] = result;
                    foreach (var key in result.Metrics.Keys.ToList())
                    {
                        singleMetric[0] = result.Metrics[key];
                        var reduced = this.Reduce(key, singleMetric, singleResult, out var aggregateFunction);
                        reduced.AggregateFunction = aggregateFunction;
                        result.Metrics[key] = reduced;
                    }
                }
                output.Add(result);
                continue;
            }

            Dictionary<string, Metric>? reducedMetrics = null;
            if (result.Metrics is not null)
            {
                reducedMetrics = new Dictionary<string, Metric>(result.Metrics.Count, StringComparer.Ordinal);
                singleResult[0] = result;
                foreach (var (key, value) in result.Metrics)
                {
                    singleMetric[0] = value;
                    var reduced = this.Reduce(key, singleMetric, singleResult, out var aggregateFunction);
                    reduced.AggregateFunction = aggregateFunction;
                    reducedMetrics[key] = reduced;
                }
            }

            output.Add(new Result
            {
                X = result.X,
                Ref = result.Ref,
                Set = result.Set,
                GroundTruthUri = result.GroundTruthUri,
                InferenceUri = result.InferenceUri,
                EvaluationUri = result.EvaluationUri,
                Metrics = reducedMetrics,
                Annotations = result.Annotations,
                PolicyResults = result.PolicyResults,
                Created = result.Created,
                Runtime = result.Runtime,
            });
        }

        return output;
    }

# pragma warning disable S3776 // Cognitive Complexity of this method is not too high
    public IEnumerable<Result>? Filter(
        IEnumerable<Tag>? includeTags,
        IEnumerable<Tag>? excludeTags,
        IReadOnlySet<string>? refs = null)
    {
        var results = refs is null
            ? this.Results
            : this.Results?.Where(x => x.Ref is not null && refs.Contains(x.Ref));

        HashSet<string>? includeRefs = null;
        var hasIncludeTags = false;
        if (includeTags is not null)
        {
            foreach (var tag in includeTags)
            {
                hasIncludeTags = true;
                if (tag.Refs is null || tag.Refs.Count == 0) continue;
                includeRefs ??= new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in tag.Refs) includeRefs.Add(r);
            }
        }

        HashSet<string>? excludeRefs = null;
        var hasExcludeTags = false;
        if (excludeTags is not null)
        {
            foreach (var tag in excludeTags)
            {
                hasExcludeTags = true;
                if (tag.Refs is null || tag.Refs.Count == 0) continue;
                excludeRefs ??= new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in tag.Refs) excludeRefs.Add(r);
            }
        }

        if (!hasIncludeTags && !hasExcludeTags) return results;
        return results?
            .Where(x =>
            {
                var hasAnnotations = x.Annotations is not null && x.Annotations.Count > 0;
                var hasMetrics = x.Metrics is not null && x.Metrics.Count > 0;
                if (x.Ref is null && hasAnnotations && !hasMetrics) return true;
                if (x.Ref is null) return !hasIncludeTags;
                if (excludeRefs is not null && excludeRefs.Contains(x.Ref)) return false;
                if (hasIncludeTags) return includeRefs is not null && includeRefs.Contains(x.Ref);
                return true;
            });
    }
# pragma warning restore S3776

    public IEnumerable<string> Sets
    {
        get => this.Results?
            .Select(x => x.Set)
            .Distinct()
            .Where(x => !string.IsNullOrEmpty(x) && !HiddenSets.Contains(x))
            .Cast<string>()
            ?? Enumerable.Empty<string>();
    }

    public string? FirstSet
    {
        get => Results?.FirstOrDefault(r => !string.IsNullOrEmpty(r.Set) && !HiddenSets.Contains(r.Set))?.Set;
    }

    public string? LastSet
    {
        get => Results?.LastOrDefault(r => !string.IsNullOrEmpty(r.Set) && !HiddenSets.Contains(r.Set))?.Set;
    }

    public string? BaselineSet
    {
        get => this.Baseline;
    }
}