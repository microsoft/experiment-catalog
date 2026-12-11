using System.Linq;
using Catalog;
using Xunit;

namespace Catalog.Tests;

public class ExperimentFilterTests
{
    [Theory]
    [InlineData(true, false, "q1")]
    [InlineData(false, true, "q2")]
    [InlineData(true, true, null)]
    public void Filter_AnnotationOnlyRefsFollowTagRulesAndDoNotLeakIntoAggregates(
        bool include,
        bool exclude,
        string? expectedRef)
    {
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            Results =
            [
                new Result { Set = "s", Ref = "q1", Metrics = new() { ["score"] = new() { Value = 1m } } },
                new Result { Set = "s", Ref = "q2", Metrics = new() { ["score"] = new() { Value = 2m } } },
                new Result { Set = "s", Ref = "q1", Annotations = [new Annotation { Text = "first note" }] },
                new Result { Set = "s", Ref = "q2", Metrics = new(), Annotations = [new Annotation { Text = "second note" }] },
            ],
        };
        var tags = new[] { new Tag { Name = "A", Refs = ["q1"] } };

        var filtered = experiment.Filter(include ? tags : null, exclude ? tags : null)!.ToList();
        var byRef = experiment.AggregateSetByRef("s", filtered)!;

        if (expectedRef is null)
        {
            Assert.Empty(filtered);
            Assert.Empty(byRef);
        }
        else
        {
            Assert.Equal(2, filtered.Count);
            Assert.All(filtered, result => Assert.Equal(expectedRef, result.Ref));
            Assert.Equal(expectedRef, Assert.Single(byRef).Key);
            Assert.Single(byRef[expectedRef].Annotations!);
        }
    }

    [Fact]
    public void Filter_IncludingAndExcludingSameTagHaveNoRefResultsInCommon()
    {
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            Results =
            [
                new Result { Set = "s", Ref = "q1", Metrics = new() { ["score"] = new() { Value = 1m } } },
                new Result { Set = "s", Ref = "q1", Annotations = [new Annotation { Text = "note" }] },
            ],
        };
        var tags = new[] { new Tag { Name = "A", Refs = ["q1"] } };

        var included = experiment.Filter(tags, null)!;
        var excluded = experiment.Filter(null, tags)!;

        Assert.Empty(included.Intersect(excluded));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Filter_SetLevelAnnotationsStillBypassTagFilters(bool include, bool exclude)
    {
        var note = new Result { Set = "s", Annotations = [new Annotation { Text = "set note" }] };
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            Results = [note],
        };
        var tags = new[] { new Tag { Name = "A", Refs = ["q1"] } };

        var filtered = experiment.Filter(include ? tags : null, exclude ? tags : null)!;

        Assert.Same(note, Assert.Single(filtered));
    }
}
