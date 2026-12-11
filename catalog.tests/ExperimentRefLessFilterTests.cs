using System.Collections.Generic;
using System.Linq;
using Catalog;
using Xunit;

namespace Catalog.Tests;

public class ExperimentRefLessFilterTests
{
    [Theory]
    [InlineData("zz", 2, 2)]
    [InlineData("q1", 1, 1)]
    [InlineData(null, 2, 2)]
    [InlineData("", 2, 2)]
    public void Filter_ExcludeOnlyKeepsRefLessMetrics(
        string? excludedRef,
        int expectedCount,
        int expectedScore)
    {
        var experiment = CreateExperiment();
        var tag = new Tag
        {
            Name = "excluded",
            Refs = excludedRef is null ? null : excludedRef.Length == 0 ? [] : [excludedRef],
        };
        var unfiltered = experiment.Filter(null, null)!.ToList();
        Assert.Equal(2, unfiltered.Count);
        Assert.Equal(2m, experiment.AggregateSet("s", unfiltered)!.Metrics!["score"].Value);

        var filtered = experiment.Filter(null, [tag])!.ToList();

        Assert.Equal(expectedCount, filtered.Count);
        Assert.Contains(experiment.Results![0], filtered);
        Assert.Equal((decimal)expectedScore, experiment.AggregateSet("s", filtered)!.Metrics!["score"].Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Filter_IncludeTagsStillRemoveRefLessMetrics(bool withExcludes)
    {
        var experiment = CreateExperiment();
        var included = new Tag { Name = "included", Refs = ["q1"] };
        var excluded = new Tag { Name = "excluded", Refs = ["zz"] };

        var filtered = experiment.Filter([included], withExcludes ? [excluded] : null)!;

        Assert.Same(experiment.Results![1], Assert.Single(filtered));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Filter_ExplicitRefBoundaryStillRemovesRefLessMetrics(bool withExcludes)
    {
        var experiment = CreateExperiment();
        var excluded = new Tag { Name = "excluded", Refs = ["zz"] };

        var filtered = experiment.Filter(
            null,
            withExcludes ? [excluded] : null,
            new HashSet<string> { "q1" })!;

        Assert.Same(experiment.Results![1], Assert.Single(filtered));
    }

    private static Experiment CreateExperiment() => new()
    {
        Name = "exp",
        Hypothesis = "test",
        Results =
        [
            new Result
            {
                Set = "s",
                Annotations = [new Annotation { Text = "set note with score" }],
                Metrics = new() { ["score"] = new() { Value = 1m } },
            },
            new Result { Set = "s", Ref = "q1", Metrics = new() { ["score"] = new() { Value = 3m } } },
        ],
    };
}
