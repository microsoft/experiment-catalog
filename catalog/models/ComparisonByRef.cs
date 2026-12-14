using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Catalog;

public class ComparisonByRef
{
    [JsonProperty("metric_definitions", NullValueHandling = NullValueHandling.Ignore)]
    public Dictionary<string, MetricDefinition>? MetricDefinitions { get; set; }

    [JsonProperty("project_baseline", NullValueHandling = NullValueHandling.Ignore)]
    public ComparisonByRefEntity? ProjectBaseline { get; set; }

    [JsonProperty("experiment_baseline", NullValueHandling = NullValueHandling.Ignore)]
    public ComparisonByRefEntity? ExperimentBaseline { get; set; }

    [JsonProperty("comparison_target", NullValueHandling = NullValueHandling.Ignore)]
    public ComparisonByRefEntity? ComparisonTarget { get; set; }

    [JsonProperty("experiment_set", NullValueHandling = NullValueHandling.Ignore)]
    public ComparisonByRefEntity? ExperimentSet { get; set; }

    /// <summary>
    /// Creates a lossless compact projection omitting redundant fields that clients can
    /// deterministically reconstruct from the dictionary key, parent entity, and metric_definitions.
    /// Does not mutate this instance.
    /// </summary>
    public ComparisonByRef ToCompact()
    {
        var defs = MetricDefinitions;
        return new ComparisonByRef
        {
            MetricDefinitions = defs,
            ProjectBaseline = CompactEntity(ProjectBaseline, defs),
            ExperimentBaseline = CompactEntity(ExperimentBaseline, defs),
            ComparisonTarget = CompactEntity(ComparisonTarget, defs),
            ExperimentSet = CompactEntity(ExperimentSet, defs),
        };
    }

    private static ComparisonByRefEntity? CompactEntity(
        ComparisonByRefEntity? entity,
        Dictionary<string, MetricDefinition>? defs)
    {
        if (entity is null) return null;
        if (entity.Results is null)
        {
            return new ComparisonByRefEntity
            {
                Project = entity.Project,
                Experiment = entity.Experiment,
                Set = entity.Set,
                Results = null,
            };
        }

        var compactResults = new Dictionary<string, Result>(entity.Results.Count, StringComparer.Ordinal);
        foreach (var (refKey, result) in entity.Results)
        {
            Dictionary<string, Metric>? compactMetrics = null;
            if (result.Metrics is not null)
            {
                compactMetrics = new Dictionary<string, Metric>(result.Metrics.Count, StringComparer.Ordinal);
                foreach (var (metricName, metric) in result.Metrics)
                {
                    MetricDefinition? def = null;
                    defs?.TryGetValue(metricName, out def);

                    var omitAggFunc = def is not null &&
                        def.AggregateFunction != AggregateFunctions.Default &&
                        metric.AggregateFunction == def.AggregateFunction;

                    var omitNormalized = def is not null &&
                        metric.Normalized.HasValue &&
                        def.TryNormalize(metric.Value, out var expectedNorm) &&
                        expectedNorm == metric.Normalized.Value;

                    var omitCv = metric.CoefficientOfVariation.HasValue &&
                        metric.StdDev.HasValue &&
                        metric.Value.HasValue &&
                        metric.Value.Value != 0m;

                    var omitRange = metric.Range.HasValue &&
                        metric.RangeMin.HasValue &&
                        metric.RangeMax.HasValue &&
                        (metric.RangeMax.Value - metric.RangeMin.Value) == metric.Range.Value;

                    compactMetrics[metricName] = new Metric
                    {
                        AggregateFunction = omitAggFunc ? null : metric.AggregateFunction,
                        Count = metric.Count,
                        UniqueRefs = metric.UniqueRefs == 1 ? null : metric.UniqueRefs,
                        Wins = metric.Wins,
                        Ties = metric.Ties,
                        Value = metric.Value,
                        Normalized = omitNormalized ? null : metric.Normalized,
                        StdDev = metric.StdDev,
                        CoefficientOfVariation = omitCv ? null : metric.CoefficientOfVariation,
                        Range = omitRange ? null : metric.Range,
                        RangeMin = metric.RangeMin,
                        RangeMax = metric.RangeMax,
                        PValue = metric.PValue,
                        CILower = metric.CILower,
                        CIUpper = metric.CIUpper,
                        Classification = metric.Classification,
                        Retrieval = metric.Retrieval,
                    };
                }
            }

            compactResults[refKey] = new Result
            {
                GroundTruthUri = result.GroundTruthUri,
                InferenceUri = result.InferenceUri,
                EvaluationUri = result.EvaluationUri,
                Metrics = compactMetrics,
                Annotations = result.Annotations,
                PolicyResults = result.PolicyResults,
            };
        }

        return new ComparisonByRefEntity
        {
            Project = entity.Project,
            Experiment = entity.Experiment,
            Set = entity.Set,
            Results = compactResults,
        };
    }
}