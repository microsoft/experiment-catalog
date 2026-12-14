using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NetBricks;

namespace Catalog;

/// <summary>
/// Provides comparison operations for experiments, including aggregate and per-ref comparisons.
/// </summary>
public class ExperimentService(
    ILogger<ExperimentService> logger,
    IStorageService storageService,
    IConfigFactory<IConfig> configFactory,
    IDerivedMetricService derivedMetricService)
{
    private const int MaxCachedComparisons = 128;
    private readonly ConcurrentDictionary<string, Comparison> comparisonCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ComparisonByRef> comparisonByRefCache = new(StringComparer.Ordinal);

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

    private static Dictionary<string, List<Result>> GroupBySet(IEnumerable<Result>? results)
    {
        var map = new Dictionary<string, List<Result>>(StringComparer.Ordinal);
        if (results is null) return map;
        foreach (var r in results)
        {
            if (string.IsNullOrEmpty(r.Set)) continue;
            if (!map.TryGetValue(r.Set, out var list))
            {
                list = new List<Result>();
                map[r.Set] = list;
            }
            list.Add(r);
        }
        return map;
    }

    private static Dictionary<string, int> CountBySet(IReadOnlyList<Result>? results)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (results is null) return counts;
        for (int i = 0; i < results.Count; i++)
        {
            var set = results[i].Set;
            if (string.IsNullOrEmpty(set)) continue;
            counts.TryGetValue(set, out var count);
            counts[set] = count + 1;
        }
        return counts;
    }

    /// <summary>
    /// Lists the distinct set names for an experiment.
    /// </summary>
    /// <param name="projectName">The project name.</param>
    /// <param name="experimentName">The experiment name.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The list of set names.</returns>
    public async Task<IList<string>> ListSetsForExperimentAsync(
        string projectName,
        string experimentName,
        CancellationToken cancellationToken = default)
    {
        var experiment = await storageService.GetExperimentAsync(projectName, experimentName, cancellationToken: cancellationToken);
        return experiment.Sets.ToList();
    }

    /// <summary>
    /// Loads include and exclude tags from comma-separated name strings.
    /// </summary>
    /// <param name="projectName">The project name.</param>
    /// <param name="includeTagsStr">Comma-separated include tag names.</param>
    /// <param name="excludeTagsStr">Comma-separated exclude tag names.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The resolved include and exclude tag lists.</returns>
    public async Task<(IList<Tag> IncludeTags, IList<Tag> ExcludeTags)> LoadTagsAsync(
        string projectName,
        string includeTagsStr,
        string excludeTagsStr,
        CancellationToken cancellationToken = default)
    {
        var includeNames = includeTagsStr.AsArray(() => [])!;
        var excludeNames = excludeTagsStr.AsArray(() => [])!;
        var includeTask = includeNames.Length == 0
            ? Task.FromResult<IList<Tag>>(Array.Empty<Tag>())
            : storageService.GetTagsAsync(projectName, includeNames, cancellationToken);
        var excludeTask = excludeNames.Length == 0
            ? Task.FromResult<IList<Tag>>(Array.Empty<Tag>())
            : storageService.GetTagsAsync(projectName, excludeNames, cancellationToken);
        await Task.WhenAll(includeTask, excludeTask);
        return (includeTask.Result, excludeTask.Result);
    }

    /// <summary>
    /// Compares an experiment's sets against its baseline, including project baseline and statistics.
    /// </summary>
    /// <param name="projectName">The project name.</param>
    /// <param name="experimentName">The experiment name.</param>
    /// <param name="includeTagsStr">Comma-separated include tag names.</param>
    /// <param name="excludeTagsStr">Comma-separated exclude tag names.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The comparison result.</returns>
    public async Task<Comparison> CompareAsync(
        string projectName,
        string experimentName,
        string includeTagsStr = "",
        string excludeTagsStr = "",
        CancellationToken cancellationToken = default,
        ComparisonTarget? target = null,
        RefFilter? refFilter = null)
    {
        var config = await configFactory.GetAsync(cancellationToken);

        string? cacheKey = null;
        if (storageService is IStorageETagProvider etagProvider)
        {
            var fingerprint = await etagProvider.TryGetComparisonFingerprintAsync(
                projectName, experimentName, includeTagsStr, excludeTagsStr, target, cancellationToken);
            if (fingerprint is not null)
            {
                cacheKey = $"cmp|{fingerprint}|rf:{refFilter?.Set}/{refFilter?.Metric}|cfg:{config.CALC_PVALUES_USING_X_SAMPLES}:{config.CONFIDENCE_LEVEL}:{config.MIN_ITERATIONS_TO_CALC_PVALUES}";
                if (comparisonCache.TryGetValue(cacheKey, out var cachedComparison))
                {
                    CatalogTelemetry.RecordCacheHit("comparison");
                    return cachedComparison;
                }
                CatalogTelemetry.RecordCacheMiss("comparison");
            }
        }

        var comparison = new Comparison();
        var derivedGroups = new List<DerivedMetricGroup>();
        IDictionary<string, Result>? projectBaselineByRef = null;
        IDictionary<string, Result>? experimentBaselineByRef = null;
        var setsByRef = new Dictionary<string, IDictionary<string, Result>>(StringComparer.Ordinal);

        var tagsTask = LoadTagsAsync(projectName, includeTagsStr, excludeTagsStr, cancellationToken);
        var metricsTask = storageService.GetMetricsAsync(projectName, cancellationToken);
        var experimentTask = storageService.GetExperimentAsync(projectName, experimentName, cancellationToken: cancellationToken);
        var baselineTask = TryGetProjectBaselineAsync(projectName, cancellationToken);
        await Task.WhenAll(tagsTask, metricsTask, experimentTask, baselineTask);

        var (includeTags, excludeTags) = tagsTask.Result;
        comparison.MetricDefinitions = metricsTask.Result.ToDictionary(x => x.Name);
        var metricDefinitionsHash = Statistics.GetMetricDefinitionsHash(comparison.MetricDefinitions.Values);
        var aggregateFunctions = new AggregateFunctionValidator(comparison.MetricDefinitions);
        var experiment = experimentTask.Result;
        experiment.MetricDefinitions = comparison.MetricDefinitions;
        var refs = await ResolveRefFilterAsync(experiment, refFilter, cancellationToken);
        comparison.RefFilterRefs = refs;

        // get the project baseline
        var baseline = baselineTask.Result;
        if (baseline is not null)
        {
            var baselineSet = baseline.BaselineSet ?? baseline.LastSet;
            var baselineFiltered = baseline.Filter(includeTags, excludeTags, refs)?.ToList() ?? [];
            var baselineSetResults = baselineFiltered
                .Where(result => result.Set == baselineSet)
                .ToList();
            baseline.MetricDefinitions = comparison.MetricDefinitions;
            comparison.ProjectBaseline = new ComparisonEntity
            {
                Project = projectName,
                Experiment = baseline.Name,
                Set = baselineSet,
                Result = string.IsNullOrEmpty(baselineSet) ? null : baseline.AggregatePreFilteredSet(baselineSet, baselineSetResults),
                Count = baseline.Results?.Count(x => x.Set == baselineSet), // unfiltered count
            };
            AddDerivedGroup(
                derivedGroups,
                comparison.ProjectBaseline.Result,
                baselineSetResults);
            projectBaselineByRef = string.IsNullOrEmpty(baselineSet)
                ? null
                : baseline.AggregatePreFilteredSetByRef(baselineSet, baselineSetResults);
            AddDerivedGroupsByRef(
                derivedGroups,
                projectBaselineByRef,
                baselineSet,
                baselineSetResults);
            aggregateFunctions.AddSet(
                $"project baseline {projectName}/{baseline.Name}/{baselineSet}", baselineSetResults);
        }

        // get the experiment baseline
        var experimentBaselineSet = experiment.BaselineSet ?? experiment.FirstSet;
        var experimentFiltered = experiment.Filter(includeTags, excludeTags, refs)?.ToList() ?? [];
        var filteredBySet = GroupBySet(experimentFiltered);
        var unfilteredCounts = CountBySet(experiment.Results);
        IReadOnlyList<Result> experimentBaselineResults =
            !string.IsNullOrEmpty(experimentBaselineSet) && filteredBySet.TryGetValue(experimentBaselineSet, out var baseList)
                ? baseList
                : Array.Empty<Result>();
        experiment.MetricDefinitions = comparison.MetricDefinitions;
        comparison.ExperimentBaseline =
            string.Equals(experiment.Baseline, ":project", StringComparison.OrdinalIgnoreCase)
            ? comparison.ProjectBaseline
            : new ComparisonEntity
            {
                Project = projectName,
                Experiment = experiment.Name,
                Set = experimentBaselineSet,
                Result = string.IsNullOrEmpty(experimentBaselineSet)
                    ? null
                    : experiment.AggregatePreFilteredSet(experimentBaselineSet, experimentBaselineResults),
                Count = !string.IsNullOrEmpty(experimentBaselineSet) && unfilteredCounts.TryGetValue(experimentBaselineSet, out var bc) ? bc : 0,
            };
        if (!ReferenceEquals(comparison.ExperimentBaseline, comparison.ProjectBaseline))
        {
            AddDerivedGroup(
                derivedGroups,
                comparison.ExperimentBaseline?.Result,
                experimentBaselineResults);
            experimentBaselineByRef = string.IsNullOrEmpty(experimentBaselineSet)
                ? null
                : experiment.AggregatePreFilteredSetByRef(experimentBaselineSet, experimentBaselineResults);
            AddDerivedGroupsByRef(
                derivedGroups,
                experimentBaselineByRef,
                experimentBaselineSet,
                experimentBaselineResults);
            aggregateFunctions.AddSet(
                $"experiment baseline {projectName}/{experiment.Name}/{experimentBaselineSet}", experimentBaselineResults);
        }
        else
        {
            experimentBaselineByRef = projectBaselineByRef;
        }

        IDictionary<string, Result>? targetByRef = experimentBaselineByRef;
        if (target is not null)
        {
            var (targetExperiment, targetResults) = await LoadTargetAsync(
                projectName, experiment, target, includeTags, excludeTags, comparison.MetricDefinitions, cancellationToken, refs);
            var targetSetResults = targetResults.Where(x => x.Set == target.Set).ToList();
            comparison.ComparisonTarget = new ComparisonEntity
            {
                Project = target.Project,
                Experiment = target.Experiment,
                Set = target.Set,
                Result = targetExperiment.AggregatePreFilteredSet(target.Set, targetSetResults),
                Count = targetExperiment.Results?.Count(x => x.Set == target.Set),
            };
            AddDerivedGroup(derivedGroups, comparison.ComparisonTarget.Result, targetSetResults);
            targetByRef = targetExperiment.AggregatePreFilteredSetByRef(target.Set, targetSetResults);
            AddDerivedGroupsByRef(derivedGroups, targetByRef, target.Set, targetSetResults);
            aggregateFunctions.AddSet(
                $"target {target.Project}/{target.Experiment}/{target.Set}", targetSetResults);
        }

        // get the sets (single-pass using pre-grouped filteredBySet & unfilteredCounts)
        var setEntities = new List<ComparisonEntity>();
        foreach (var setName in experiment.Sets)
        {
            IReadOnlyList<Result> setResults = filteredBySet.TryGetValue(setName, out var list)
                ? list
                : Array.Empty<Result>();
            var aggregated = experiment.AggregatePreFilteredSet(setName, setResults);
            var unfilteredSetCount = unfilteredCounts.TryGetValue(setName, out var c) ? c : 0;

            // find matching statistics
            var statistics = target is null && refFilter is null ? experiment.Statistics?.LastOrDefault(y =>
            {
                if (y.Set != setName) return false;
                if (y.BaselineExperiment != comparison.ExperimentBaseline?.Experiment) return false;
                if (y.BaselineSet != comparison.ExperimentBaseline?.Set) return false;
                if (y.BaselineResultCount != comparison.ExperimentBaseline?.Count) return false;
                if (y.SetResultCount != unfilteredSetCount) return false; // unfiltered count
                if (y.NumSamples != config.CALC_PVALUES_USING_X_SAMPLES) return false;
                if (y.ConfidenceLevel != config.CONFIDENCE_LEVEL) return false;
                if (y.MinIterations != config.MIN_ITERATIONS_TO_CALC_PVALUES) return false;
                if (y.MetricDefinitionsHash != metricDefinitionsHash) return false;
                return true;
            }) : null;

            // fold statistics into result metrics
            if (statistics?.Metrics is not null && aggregated.Metrics is not null)
            {
                foreach (var (metricName, statisticsMetric) in statistics.Metrics)
                {
                    if (aggregated.Metrics.TryGetValue(metricName, out var resultMetric))
                    {
                        resultMetric.PValue = statisticsMetric.PValue;
                        resultMetric.CILower = statisticsMetric.CILower;
                        resultMetric.CIUpper = statisticsMetric.CIUpper;
                    }
                }
            }

            var entity = new ComparisonEntity
            {
                Project = projectName,
                Experiment = experiment.Name,
                Set = setName,
                Result = aggregated,
            };
            AddDerivedGroup(derivedGroups, entity.Result, setResults);
            var setByRef = experiment.AggregatePreFilteredSetByRef(setName, setResults);
            setsByRef[setName] = setByRef;
            AddDerivedGroupsByRef(derivedGroups, setByRef, setName, setResults);
            aggregateFunctions.AddSet($"{projectName}/{experiment.Name}/{setName}", setResults);
            setEntities.Add(entity);
        }
        comparison.Sets = setEntities;

        aggregateFunctions.Validate();
        await derivedMetricService.ApplyAsync(
            derivedGroups,
            comparison.MetricDefinitions,
            cancellationToken);

        var effectiveTarget = comparison.ComparisonTarget ?? comparison.ExperimentBaseline;
        if (!IsSameEntity(comparison.ProjectBaseline, effectiveTarget))
        {
            ComparisonMetricCalculator.ApplyWinAndTieCounts(
                comparison.ProjectBaseline?.Result,
                projectBaselineByRef,
                targetByRef,
                comparison.MetricDefinitions);
        }
        if (target is not null && !IsSameEntity(comparison.ExperimentBaseline, effectiveTarget))
        {
            ComparisonMetricCalculator.ApplyWinAndTieCounts(
                comparison.ExperimentBaseline?.Result,
                experimentBaselineByRef,
                targetByRef,
                comparison.MetricDefinitions);
        }
        foreach (var entity in comparison.Sets)
        {
            if (entity.Set is null ||
                IsSameEntity(entity, effectiveTarget) ||
                !setsByRef.TryGetValue(entity.Set, out var setByRef))
            {
                continue;
            }
            ComparisonMetricCalculator.ApplyWinAndTieCounts(
                entity.Result,
                setByRef,
                targetByRef,
                comparison.MetricDefinitions);
        }

        if (cacheKey is not null)
        {
            comparisonCache[cacheKey] = comparison;
            TrimCacheIfNeeded(comparisonCache, MaxCachedComparisons);
        }

        return comparison;
    }

    private async Task<Experiment?> TryGetProjectBaselineAsync(string projectName, CancellationToken cancellationToken)
    {
        try
        {
            return await storageService.GetProjectBaselineAsync(projectName, cancellationToken);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Failed to get baseline experiment for project {projectName}.", projectName);
            return null;
        }
    }

    /// <summary>
    /// Compares an experiment set against its baseline on a per-ref basis.
    /// </summary>
    /// <param name="projectName">The project name.</param>
    /// <param name="experimentName">The experiment name.</param>
    /// <param name="setName">The set name to compare.</param>
    /// <param name="includeTagsStr">Comma-separated include tag names.</param>
    /// <param name="excludeTagsStr">Comma-separated exclude tag names.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The per-ref comparison result.</returns>
    public async Task<ComparisonByRef> CompareByRefAsync(
        string projectName,
        string experimentName,
        string setName,
        string includeTagsStr = "",
        string excludeTagsStr = "",
        CancellationToken cancellationToken = default,
        ComparisonTarget? target = null,
        RefFilter? refFilter = null)
    {
        string? cacheKey = null;
        if (storageService is IStorageETagProvider etagProvider)
        {
            var fingerprint = await etagProvider.TryGetComparisonFingerprintAsync(
                projectName, experimentName, includeTagsStr, excludeTagsStr, target, cancellationToken);
            if (fingerprint is not null)
            {
                cacheKey = $"cbr|{fingerprint}|set:{setName}|rf:{refFilter?.Set}/{refFilter?.Metric}";
                if (comparisonByRefCache.TryGetValue(cacheKey, out var cached))
                {
                    CatalogTelemetry.RecordCacheHit("comparison_by_ref");
                    return cached;
                }
                CatalogTelemetry.RecordCacheMiss("comparison_by_ref");
            }
        }

        var comparison = new ComparisonByRef();
        var derivedGroups = new List<DerivedMetricGroup>();

        var tagsTask = LoadTagsAsync(projectName, includeTagsStr, excludeTagsStr, cancellationToken);
        var metricsTask = storageService.GetMetricsAsync(projectName, cancellationToken);
        var experimentTask = storageService.GetExperimentAsync(projectName, experimentName, cancellationToken: cancellationToken);
        var baselineTask = TryGetProjectBaselineAsync(projectName, cancellationToken);
        await Task.WhenAll(tagsTask, metricsTask, experimentTask, baselineTask);

        var (includeTags, excludeTags) = tagsTask.Result;
        comparison.MetricDefinitions = metricsTask.Result.ToDictionary(x => x.Name);
        var aggregateFunctions = new AggregateFunctionValidator(comparison.MetricDefinitions);
        var experiment = experimentTask.Result;
        experiment.MetricDefinitions = comparison.MetricDefinitions;
        var refs = await ResolveRefFilterAsync(experiment, refFilter, cancellationToken);

        // get the project baseline
        var baseline = baselineTask.Result;
        if (baseline is not null)
        {
            var baselineSet = baseline.BaselineSet ?? baseline.LastSet;
            var baselineFiltered = baseline.Filter(includeTags, excludeTags, refs)?.ToList() ?? [];
            var baselineSetResults = baselineFiltered.Where(result => result.Set == baselineSet).ToList();
            baseline.MetricDefinitions = comparison.MetricDefinitions;
            comparison.ProjectBaseline = new ComparisonByRefEntity
            {
                Project = projectName,
                Experiment = baseline.Name,
                Set = baselineSet,
                Results = string.IsNullOrEmpty(baselineSet)
                    ? null
                    : baseline.AggregatePreFilteredSetByRef(baselineSet, baselineSetResults),
            };
            AddDerivedGroupsByRef(
                derivedGroups,
                comparison.ProjectBaseline.Results,
                baselineSet,
                baselineSetResults);
            aggregateFunctions.AddSet(
                $"project baseline {projectName}/{baseline.Name}/{comparison.ProjectBaseline.Set}",
                baselineSetResults,
                byRefOnly: true);
        }

        // get the experiment info
        var experimentFiltered = experiment.Filter(includeTags, excludeTags, refs)?.ToList() ?? [];
        var filteredBySet = GroupBySet(experimentFiltered);
        experiment.MetricDefinitions = comparison.MetricDefinitions;

        // get the experiment baseline
        if (string.Equals(experiment.Baseline, ":project", StringComparison.OrdinalIgnoreCase))
        {
            comparison.ExperimentBaseline = comparison.ProjectBaseline;
        }
        else
        {
            var expBaseSet = experiment.BaselineSet ?? experiment.FirstSet;
            IReadOnlyList<Result> expBaseResults =
                !string.IsNullOrEmpty(expBaseSet) && filteredBySet.TryGetValue(expBaseSet, out var bList)
                    ? bList
                    : Array.Empty<Result>();
            comparison.ExperimentBaseline = new ComparisonByRefEntity
            {
                Project = projectName,
                Experiment = experiment.Name,
                Set = expBaseSet,
                Results = string.IsNullOrEmpty(expBaseSet)
                    ? null
                    : experiment.AggregatePreFilteredSetByRef(expBaseSet, expBaseResults),
            };
            AddDerivedGroupsByRef(
                derivedGroups,
                comparison.ExperimentBaseline.Results,
                expBaseSet,
                expBaseResults);
            aggregateFunctions.AddSet(
                $"experiment baseline {projectName}/{experiment.Name}/{comparison.ExperimentBaseline.Set}",
                expBaseResults,
                byRefOnly: true);
        }

        if (target is not null)
        {
            var (targetExperiment, targetResults) = await LoadTargetAsync(
                projectName, experiment, target, includeTags, excludeTags, comparison.MetricDefinitions, cancellationToken, refs);
            var targetSetResults = targetResults.Where(result => result.Set == target.Set).ToList();
            comparison.ComparisonTarget = new ComparisonByRefEntity
            {
                Project = target.Project,
                Experiment = target.Experiment,
                Set = target.Set,
                Results = targetExperiment.AggregatePreFilteredSetByRef(target.Set, targetSetResults),
            };
            AddDerivedGroupsByRef(derivedGroups, comparison.ComparisonTarget.Results, target.Set, targetSetResults);
            aggregateFunctions.AddSet(
                $"target {target.Project}/{target.Experiment}/{target.Set}",
                targetSetResults,
                byRefOnly: true);
        }

        // get the set experiment
        IReadOnlyList<Result> namedSetResults =
            filteredBySet.TryGetValue(setName, out var sList) ? sList : Array.Empty<Result>();
        comparison.ExperimentSet = new ComparisonByRefEntity
        {
            Project = projectName,
            Experiment = experiment.Name,
            Set = setName,
            Results = experiment.AggregatePreFilteredSetByRef(setName, namedSetResults),
        };
        AddDerivedGroupsByRef(
            derivedGroups,
            comparison.ExperimentSet.Results,
            setName,
            namedSetResults);
        aggregateFunctions.AddSet(
            $"{projectName}/{experiment.Name}/{setName}",
            namedSetResults,
            byRefOnly: true);

        aggregateFunctions.Validate();
        await derivedMetricService.ApplyAsync(
            derivedGroups,
            comparison.MetricDefinitions,
            cancellationToken);

        if (cacheKey is not null)
        {
            comparisonByRefCache[cacheKey] = comparison;
            TrimCacheIfNeeded(comparisonByRefCache, MaxCachedComparisons);
        }

        return comparison;
    }

    private async Task<(Experiment Experiment, List<Result> Results)> LoadTargetAsync(
        string currentProject,
        Experiment currentExperiment,
        ComparisonTarget target,
        IList<Tag> includeTags,
        IList<Tag> excludeTags,
        Dictionary<string, MetricDefinition> metricDefinitions,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? refs = null)
    {
        var experiment = target.Project == currentProject && target.Experiment == currentExperiment.Name
            ? currentExperiment
            : await storageService.GetExperimentAsync(
                target.Project, target.Experiment, cancellationToken: cancellationToken);
        if (!experiment.Sets.Contains(target.Set))
        {
            throw new HttpException(404, "comparison target set not found.");
        }
        experiment.MetricDefinitions = metricDefinitions;
        var results = target.Project == currentProject
            ? experiment.Filter(includeTags, excludeTags, refs)?.ToList() ?? []
            : experiment.Filter(null, null, refs)?.ToList() ?? [];
        return (experiment, results);
    }

    private async Task<IReadOnlySet<string>?> ResolveRefFilterAsync(
        Experiment experiment,
        RefFilter? filter,
        CancellationToken cancellationToken)
    {
        if (filter is null) return null;
        if (string.IsNullOrWhiteSpace(filter.Set) || string.IsNullOrWhiteSpace(filter.Metric))
        {
            throw new HttpException(400, "ref-set and ref-metric must both be provided.");
        }
        if (!experiment.Sets.Contains(filter.Set))
        {
            throw new HttpException(404, "ref filter set not found.");
        }
        var results = experiment.Results?.Where(x => x.Set == filter.Set).ToList() ?? [];
        var byRef = experiment.AggregateSetByRef(filter.Set, results);
        var groups = new List<DerivedMetricGroup>();
        AddDerivedGroupsByRef(groups, byRef, filter.Set, results);
        await derivedMetricService.ApplyAsync(groups, experiment.MetricDefinitions!, cancellationToken);
        return byRef?
            .Where(x => x.Value.Metrics?.ContainsKey(filter.Metric) == true)
            .Select(x => x.Key)
            .ToHashSet(StringComparer.Ordinal) ?? [];
    }

    /// <summary>
    /// Gets per-result details for a named set in an experiment, with optional support doc URI formatting.
    /// </summary>
    /// <param name="projectName">The project name.</param>
    /// <param name="experimentName">The experiment name.</param>
    /// <param name="setName">The set name.</param>
    /// <param name="includeTagsStr">Comma-separated include tag names.</param>
    /// <param name="excludeTagsStr">Comma-separated exclude tag names.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The individual results for the named set.</returns>
    public async Task<IEnumerable<Result>> GetNamedSetAsync(
        string projectName,
        string experimentName,
        string setName,
        string includeTagsStr = "",
        string excludeTagsStr = "",
        CancellationToken cancellationToken = default,
        string? metricProject = null)
    {
        var metricsTask = storageService.GetMetricsAsync(metricProject ?? projectName, cancellationToken);
        var experimentTask = storageService.GetExperimentAsync(projectName, experimentName, cancellationToken: cancellationToken);
        var tagsTask = LoadTagsAsync(projectName, includeTagsStr, excludeTagsStr, cancellationToken);
        var configTask = configFactory.GetAsync(cancellationToken);
        await Task.WhenAll(metricsTask, experimentTask, tagsTask, configTask);

        var metricDefinitions = metricsTask.Result.ToDictionary(x => x.Name);
        var experiment = experimentTask.Result;
        var (includeTags, excludeTags) = tagsTask.Result;
        var experimentFiltered = experiment.Filter(includeTags, excludeTags);
        experiment.MetricDefinitions = metricDefinitions;

        var results = experiment.AggregateSetByEachResultReadOnly(setName, experimentFiltered)
            ?? Enumerable.Empty<Result>();

        // add the support docs
        var config = configTask.Result;
        if (!string.IsNullOrEmpty(config.PATH_TEMPLATE))
        {
            foreach (var result in results)
            {
                if (!string.IsNullOrEmpty(result.GroundTruthUri)) result.GroundTruthUri = string.Format(config.PATH_TEMPLATE, result.GroundTruthUri);
                if (!string.IsNullOrEmpty(result.InferenceUri)) result.InferenceUri = string.Format(config.PATH_TEMPLATE, result.InferenceUri);
                if (!string.IsNullOrEmpty(result.EvaluationUri)) result.EvaluationUri = string.Format(config.PATH_TEMPLATE, result.EvaluationUri);
            }
        }

        return results;
    }

    public async Task<IList<ChartResult>> GetNamedSetForChartAsync(
        string projectName,
        string experimentName,
        string setName,
        string includeTagsStr = "",
        string excludeTagsStr = "",
        CancellationToken cancellationToken = default,
        string? metricProject = null)
    {
        var metricsTask = storageService.GetMetricsAsync(metricProject ?? projectName, cancellationToken);
        var experimentTask = storageService.GetExperimentAsync(projectName, experimentName, cancellationToken: cancellationToken);
        var tagsTask = LoadTagsAsync(projectName, includeTagsStr, excludeTagsStr, cancellationToken);
        await Task.WhenAll(metricsTask, experimentTask, tagsTask);

        var metricDefinitions = metricsTask.Result.ToDictionary(x => x.Name);
        var experiment = experimentTask.Result;
        var (includeTags, excludeTags) = tagsTask.Result;
        var experimentFiltered = experiment.Filter(includeTags, excludeTags);
        experiment.MetricDefinitions = metricDefinitions;

        var results = experiment.AggregateSetByEachResultReadOnly(setName, experimentFiltered);
        if (results is null) return Array.Empty<ChartResult>();

        var chartResults = new List<ChartResult>();
        foreach (var r in results)
        {
            Dictionary<string, ChartMetric>? chartMetrics = null;
            if (r.Metrics is not null && r.Metrics.Count > 0)
            {
                chartMetrics = new Dictionary<string, ChartMetric>(r.Metrics.Count, StringComparer.Ordinal);
                foreach (var (key, metric) in r.Metrics)
                {
                    chartMetrics[key] = new ChartMetric { Value = metric.Value };
                }
            }

            chartResults.Add(new ChartResult
            {
                Ref = r.Ref,
                Metrics = chartMetrics,
                Annotations = string.IsNullOrEmpty(r.Ref) && r.Annotations is { Count: > 0 } ? r.Annotations : null,
            });
        }
        return chartResults;
    }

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

    private static bool IsSameEntity(
        ComparisonEntity? left,
        ComparisonEntity? right) =>
        left is not null &&
        right is not null &&
        left.Project == right.Project &&
        left.Experiment == right.Experiment &&
        left.Set == right.Set;

    private static void AddDerivedGroupsByRef(
        ICollection<DerivedMetricGroup> groups,
        ComparisonByRefEntity? entity,
        IReadOnlyCollection<Result> results)
    {
        if (entity?.Results is null || string.IsNullOrEmpty(entity.Set)) return;
        AddDerivedGroupsByRef(groups, entity.Results, entity.Set, results);
    }

    private static void AddDerivedGroupsByRef(
        ICollection<DerivedMetricGroup> groups,
        IDictionary<string, Result>? targets,
        string? set,
        IReadOnlyCollection<Result> results)
    {
        if (targets is null || string.IsNullOrEmpty(set)) return;
        var resultsByRef = results
            .Where(result => result.Set == set && !string.IsNullOrEmpty(result.Ref))
            .GroupBy(result => result.Ref!)
            .ToDictionary(group => group.Key, group => group.AsEnumerable());
        foreach (var (reference, target) in targets)
        {
            resultsByRef.TryGetValue(reference, out var matchingResults);
            AddDerivedGroup(
                groups,
                target,
                matchingResults ?? []);
        }
    }
}
