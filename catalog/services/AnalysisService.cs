using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Catalog;

/// <summary>
/// Provides analysis operations for experiments and metrics.
/// </summary>
public class AnalysisService(
    IStorageService storageService,
    IDerivedMetricService derivedMetricService)
{
    /// <summary>
    /// Analyzes which tags have the most meaningful impact on a specific metric.
    /// </summary>
    /// <param name="request">The meaningful tags request.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A response containing tags ordered by their impact.</returns>
    public async Task<MeaningfulTagsResponse> GetMeaningfulTagsAsync(
        MeaningfulTagsRequest request,
        CancellationToken cancellationToken = default)
    {
        var diffs = new List<TagDiff>();

        var experimentTask = storageService.GetExperimentAsync(
            request.Project,
            request.Experiment,
            cancellationToken: cancellationToken);
        var metricsTask = storageService.GetMetricsAsync(
            request.Project,
            cancellationToken);
        var listTagsTask = storageService.ListTagsAsync(request.Project, cancellationToken);
        var excludeTagsTask = request.ExcludeTags is not null
            ? GetNullableTagsAsync(request.Project, request.ExcludeTags, cancellationToken)
            : Task.FromResult<IList<Tag>?>(null);
        await Task.WhenAll(experimentTask, metricsTask, listTagsTask, excludeTagsTask);

        var experiment = experimentTask.Result;
        var metricDefinitions = metricsTask.Result.ToDictionary(definition => definition.Name);
        var aggregateFunctions = new AggregateFunctionValidator(metricDefinitions, request.Metric);
        experiment.MetricDefinitions = metricDefinitions;

        var target = request.CompareTo == MeaningfulTagsComparisonMode.Baseline
            ? request.ComparisonTarget
            : null;
        var includeTagsTask = storageService.GetTagsAsync(request.Project, listTagsTask.Result, cancellationToken);
        var baselineTask = request.CompareTo == MeaningfulTagsComparisonMode.Baseline
            ? target is null
                ? Task.FromResult<Experiment?>(experiment)
                : GetNullableExperimentAsync(target.Project, target.Experiment, cancellationToken)
            : Task.FromResult<Experiment?>(null);
        await Task.WhenAll(includeTagsTask, baselineTask);

        var baseline = baselineTask.Result;
        if (baseline is not null) baseline.MetricDefinitions = metricDefinitions;
        if (target is not null && !baseline!.Sets.Contains(target.Set))
            throw new HttpException(404, "comparison target set not found.");

        var includeTags = includeTagsTask.Result;
        var excludeTags = excludeTagsTask.Result;

        // Pre-filter to only the requested set (and baseline set) once before iterating over tags
        var experimentSetScope = experiment.CloneShallow();
        experimentSetScope.Results = experiment.Results?.Where(r => r.Set == request.Set).ToList() ?? [];
        var experimentExcluded = experimentSetScope.Filter(null, excludeTags)?.ToList() ?? [];
        experimentSetScope.Results = experimentExcluded;

        var derivedGroups = new List<DerivedMetricGroup>();
        Result? averageResult = null;
        if (request.CompareTo == MeaningfulTagsComparisonMode.Average)
        {
            averageResult = experimentSetScope.AggregatePreFilteredSet(request.Set, experimentExcluded);
            AddDerivedGroup(derivedGroups, averageResult, experimentExcluded);
            aggregateFunctions.Add(
                $"average {request.Project}/{experiment.Name}/{request.Set}",
                experimentExcluded);
        }

        string? baselineSet = null;
        Experiment? baselineSetScope = null;
        List<Result>? crossProjectBaselineResults = null;
        if (baseline is not null)
        {
            baselineSet = target?.Set ?? baseline.BaselineSet ?? baseline.FirstSet;
            var rawBaselineSetResults = baseline.Results?.Where(r => r.Set == baselineSet).ToList() ?? [];
            baselineSetScope = baseline.CloneShallow();
            if (target is not null && target.Project != request.Project)
            {
                crossProjectBaselineResults = rawBaselineSetResults;
                baselineSetScope.Results = rawBaselineSetResults;
            }
            else
            {
                baselineSetScope.Results = rawBaselineSetResults;
                baselineSetScope.Results = baselineSetScope.Filter(null, excludeTags)?.ToList() ?? [];
            }
        }

        var aggregations = new List<TagAggregation>(includeTags.Count);
        foreach (var tag in includeTags)
        {
            var experimentResults = experimentSetScope.Filter([tag], null)?.ToList() ?? [];
            var experimentResult = experimentSetScope.AggregatePreFilteredSet(request.Set, experimentResults);
            AddDerivedGroup(derivedGroups, experimentResult, experimentResults);
            aggregateFunctions.Add(
                $"tag '{tag.Name}' {request.Project}/{experiment.Name}/{request.Set}",
                experimentResults);

            Result? baselineResult = null;
            if (baselineSetScope is not null && !string.IsNullOrEmpty(baselineSet))
            {
                var baselineResults = crossProjectBaselineResults
                    ?? baselineSetScope.Filter([tag], null)?.ToList()
                    ?? [];
                baselineResult = baselineSetScope.AggregatePreFilteredSet(baselineSet, baselineResults);
                AddDerivedGroup(derivedGroups, baselineResult, baselineResults);
                aggregateFunctions.Add(
                    $"tag '{tag.Name}' baseline {target?.Project ?? request.Project}/{baseline!.Name}/{baselineSet}",
                    baselineResults);
            }
            aggregations.Add(new TagAggregation(tag, experimentResult, baselineResult));
        }

        aggregateFunctions.Validate();
        await derivedMetricService.ApplyAsync(
            derivedGroups,
            metricDefinitions,
            cancellationToken);

        decimal compareToDefault = 0.0M;
        if (averageResult?.Metrics?.TryGetValue(request.Metric, out var averageMetric) == true)
        {
            compareToDefault = averageMetric.Value ?? 0.0M;
        }

        foreach (var aggregation in aggregations)
        {
            Metric? experimentTagMetric = null;
            aggregation.Experiment?.Metrics?.TryGetValue(request.Metric, out experimentTagMetric);

            decimal? compareTo = compareToDefault;
            if (baseline is not null)
            {
                Metric? baselineTagMetric = null;
                aggregation.Baseline?.Metrics?.TryGetValue(request.Metric, out baselineTagMetric);
                compareTo = baselineTagMetric?.Value;
            }

            if (experimentTagMetric?.Value is not null && compareTo is not null)
            {
                var diff = (decimal)(experimentTagMetric.Value - compareTo);
                diffs.Add(new TagDiff
                {
                    Tag = aggregation.Tag.Name,
                    Diff = diff,
                    Impact = diff * (experimentTagMetric.Count ?? 0),
                    Count = experimentTagMetric.Count,
                });
            }
        }

        return new MeaningfulTagsResponse { Tags = diffs.OrderBy(x => x.Impact) };
    }

    private async Task<IList<Tag>?> GetNullableTagsAsync(
        string project,
        IEnumerable<string> tags,
        CancellationToken cancellationToken) =>
        await storageService.GetTagsAsync(project, tags, cancellationToken);

    private async Task<Experiment?> GetNullableExperimentAsync(
        string project,
        string experiment,
        CancellationToken cancellationToken) =>
        await storageService.GetExperimentAsync(project, experiment, cancellationToken: cancellationToken);

    private static void AddDerivedGroup(
        ICollection<DerivedMetricGroup> groups,
        Result? target,
        IEnumerable<Result> results)
    {
        if (target is null) return;
        groups.Add(new DerivedMetricGroup(
            groups.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            results.ToList(),
            target));
    }

    private sealed record TagAggregation(
        Tag Tag,
        Result? Experiment,
        Result? Baseline);
}
