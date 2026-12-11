using System.Collections.Generic;
using System.Linq;

namespace Catalog;

internal sealed class AggregateFunctionValidator(
    IReadOnlyDictionary<string, MetricDefinition> definitions,
    string? metricName = null)
{
    private readonly List<(string Name, string Metric, AggregateFunctions Function)> groups = [];

    public void Add(string name, IEnumerable<Result> results)
    {
        var metrics = results
            .Where(result => result.Metrics is not null)
            .SelectMany(result => result.Metrics!)
            .Where(pair => metricName is null || pair.Key == metricName)
            .GroupBy(pair => pair.Key);
        foreach (var group in metrics)
        {
            var configured = definitions.GetValueOrDefault(group.Key)?.AggregateFunction
                ?? AggregateFunctions.Default;
            var function = Experiment.ResolveAggregateFunction(
                group.Key, group.Select(pair => pair.Value).ToList(), configured);
            groups.Add((name, group.Key, function));
        }
    }

    public void AddSet(string name, IEnumerable<Result> results, bool byRefOnly = false)
    {
        var rows = results.ToList();
        if (!byRefOnly) Add(name, rows);
        foreach (var group in rows.Where(row => !string.IsNullOrEmpty(row.Ref)).GroupBy(row => row.Ref))
        {
            Add($"{name} (ref '{group.Key}')", group);
        }
    }

    public void Validate()
    {
        var resolved = new Dictionary<string, (string Group, AggregateFunctions Function)>();
        foreach (var (name, metric, function) in groups)
        {
            if (resolved.TryGetValue(metric, out var previous) && previous.Function != function)
            {
                throw new HttpException(
                    400,
                    $"Metric '{metric}' uses conflicting aggregate functions: " +
                    $"{previous.Function} in '{previous.Group}' and {function} in '{name}'. " +
                    "Use consistent metric values or configure an aggregate function compatible with all groups.");
            }
            resolved.TryAdd(metric, (name, function));
        }
    }
}
