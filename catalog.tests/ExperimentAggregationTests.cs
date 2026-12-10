using System;
using System.Collections.Generic;
using System.Linq;
using Catalog;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Catalog.Tests;

public class ExperimentAggregationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AggregateSet_MixedShapesAreOrderIndependentAndDoNotChangeDefinitions(
        bool classificationsFirst,
        bool storedDefault)
    {
        var definitions = storedDefault
            ? CreateDefinitions("accuracy", AggregateFunctions.Default)
            : new Dictionary<string, MetricDefinition>();
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            MetricDefinitions = definitions,
            Results =
            [
                new Result { Set = "numeric", Ref = "q1", Metrics = new() { ["accuracy"] = new() { Value = 0.8m } } },
                new Result { Set = "labels", Ref = "q1", Metrics = new() { ["accuracy"] = new() { Classification = "t+" } } },
                new Result { Set = "labels", Ref = "q2", Metrics = new() { ["accuracy"] = new() { Classification = "f+" } } },
            ],
        };
        var target = new Experiment
        {
            Name = "target",
            Hypothesis = "test",
            MetricDefinitions = definitions,
            Results = experiment.Results,
        };

        var first = classificationsFirst ? "labels" : "numeric";
        var second = classificationsFirst ? "numeric" : "labels";
        var firstMetric = target.AggregateSet(first)!.Metrics!["accuracy"];
        var secondMetric = experiment.AggregateSet(second)!.Metrics!["accuracy"];

        Assert.Equal(classificationsFirst ? 0.5m : 0.8m, firstMetric.Value);
        Assert.Equal(classificationsFirst ? 0.8m : 0.5m, secondMetric.Value);
        Assert.Equal(classificationsFirst ? 2 : 1, firstMetric.UniqueRefs);
        Assert.Equal(classificationsFirst ? 1 : 2, secondMetric.UniqueRefs);
        if (classificationsFirst) experiment.Results!.Reverse();
        var allSets = experiment.AggregateAllSets().ToDictionary(result => result.Set!);
        Assert.Equal(0.8m, allSets["numeric"].Metrics!["accuracy"].Value);
        Assert.Equal(0.5m, allSets["labels"].Metrics!["accuracy"].Value);
        if (storedDefault)
        {
            Assert.Equal(AggregateFunctions.Default, Assert.Single(definitions).Value.AggregateFunction);
        }
        else
        {
            Assert.Empty(definitions);
        }
    }

    [Theory]
    [InlineData("cost", AggregateFunctions.Default, 3)]
    [InlineData("count", AggregateFunctions.Default, 3)]
    [InlineData("accuracy", AggregateFunctions.Default, 1.5)]
    [InlineData("cost", AggregateFunctions.Average, 1.5)]
    public void AggregateSet_ResolutionPreservesConfiguredFunctionAndNormalization(
        string key,
        AggregateFunctions configuredFunction,
        double expected)
    {
        var definitions = CreateDefinitions(key, configuredFunction);
        definitions[key].Min = 0;
        definitions[key].Max = 3;
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            MetricDefinitions = definitions,
            Results =
            [
                new Result { Set = "set-a", Metrics = new() { [key] = new() { Value = 1m } } },
                new Result { Set = "set-a", Metrics = new() { [key] = new() { Value = 2m } } },
            ],
        };

        var metric = experiment.AggregateSet("set-a")!.Metrics![key];

        Assert.Equal((decimal)expected, metric.Value);
        Assert.Equal(configuredFunction, definitions[key].AggregateFunction);
        if (expected == 1.5) Assert.Equal(0.5m, metric.Normalized);
    }

    [Fact]
    public void Aggregate_ExposesResolvedFunctionWithoutChangingDefinitionsOrRawMetrics()
    {
        var raw = new Metric { Value = 0.25m };
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            MetricDefinitions = CreateDefinitions("cost", AggregateFunctions.Default),
            Results =
            [
                new Result { Set = "set-a", Ref = "q1", Metrics = new() { ["cost"] = raw } },
            ],
        };

        var aggregate = experiment.AggregateSet("set-a")!.Metrics!["cost"];
        var perRef = experiment.AggregateSetByRef("set-a")!["q1"].Metrics!["cost"];
        var iteration = Assert.Single(experiment.AggregateSetByEachResult("set-a")!).Metrics!["cost"];

        Assert.Equal("Cost", (string?)JObject.FromObject(aggregate)["aggregate_function"]);
        Assert.Equal("Cost", (string?)JObject.FromObject(perRef)["aggregate_function"]);
        Assert.Equal("Cost", (string?)JObject.FromObject(iteration)["aggregate_function"]);
        Assert.Same(raw, experiment.Results[0].Metrics!["cost"]);
        Assert.Null(JObject.FromObject(experiment.Results[0].Metrics!["cost"])["aggregate_function"]);
        Assert.Equal(AggregateFunctions.Default, experiment.MetricDefinitions["cost"].AggregateFunction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AggregateSetByEachResult_PreservesClassificationsAndSubsequentAggregates(bool storedDefault)
    {
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            MetricDefinitions = storedDefault
                ? CreateDefinitions("precision", AggregateFunctions.Default)
                : new Dictionary<string, MetricDefinition>(),
            Results =
            [
                new Result { Set = "set-a", Ref = "q1", Metrics = new() { ["precision"] = new() { Classification = "t+" } } },
                new Result { Set = "set-a", Ref = "q2", Metrics = new() { ["precision"] = new() { Classification = "t-" } } },
            ],
        };

        AssertIterationReadPreservesSourceAndAggregates(experiment, "precision", [1m, 0m]);

        Assert.Equal(new[] { "t+", "t-" }, experiment.Results.Select(row => row.Metrics!["precision"].Classification));
        Assert.Equal(1m, experiment.AggregateSet("set-a")!.Metrics!["precision"].Value);
        Assert.Equal(AggregateFunctions.Precision, experiment.AggregateSet("set-a")!.Metrics!["precision"].AggregateFunction);
    }

    [Theory]
    [InlineData(AggregateFunctions.Precision)]
    [InlineData(AggregateFunctions.MacroPrecision)]
    public void AggregateSetByEachResult_PreservesRetrievalInputsAndSubsequentAggregates(AggregateFunctions function)
    {
        var experiment = CreateRetrievalExperiment(function);

        AssertIterationReadPreservesSourceAndAggregates(experiment, "retrieval", [2m / 3m, 1m]);

        Assert.All(experiment.Results!, row => Assert.NotNull(row.Metrics!["retrieval"].Retrieval));
        Assert.Equal(function, experiment.MetricDefinitions!["retrieval"].AggregateFunction);
    }

    [Fact]
    public void AggregateSetByEachResult_CopiesResponseFieldsAndPreservesFilteringOrderAndEmptyMetrics()
    {
        var source = new Result
        {
            X = "R",
            Set = "set-a",
            Ref = "q1",
            GroundTruthUri = "ground-truth.json",
            InferenceUri = "inference.json",
            EvaluationUri = "evaluation.json",
            Created = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            Runtime = 12,
            Annotations = [new Annotation { Text = "reviewed", Uri = "review.json" }],
            PolicyResults = new() { ["policy"] = new PolicyResult { Pass = 1, Fail = 2 } },
            Metrics = new(StringComparer.OrdinalIgnoreCase) { ["cost"] = new Metric { Value = 2m } },
        };
        var results = new List<Result>
        {
            new() { Set = "other", Ref = "excluded", Metrics = new() { ["cost"] = new() { Value = 99m } } },
            source,
            new() { Set = "set-a", Ref = "no-metrics", GroundTruthUri = "missing.json" },
            new() { Set = "set-a", Ref = "empty-metrics", GroundTruthUri = "empty.json", Metrics = new() },
        };
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            Results = [new Result { Set = "set-a", Ref = "not-in-supplied-results" }],
        };
        var sourceBefore = JArray.FromObject(results);
        var expected = JObject.FromObject(source);
        expected["metrics"] = JObject.FromObject(new Dictionary<string, Metric>
        {
            ["cost"] = new() { Value = 2m, Count = 1, AggregateFunction = AggregateFunctions.Cost },
        });

        var response = experiment.AggregateSetByEachResult("set-a", results)!.ToList();

        Assert.Equal(new[] { "q1", "no-metrics", "empty-metrics" }, response.Select(row => row.Ref));
        Assert.True(JToken.DeepEquals(expected, JObject.FromObject(response[0])));
        Assert.NotSame(source, response[0]);
        Assert.NotSame(source.Metrics, response[0].Metrics);
        Assert.Equal(2m, response[0].Metrics!["COST"].Value);
        Assert.Null(response[1].Metrics);
        Assert.Empty(response[2].Metrics!);
        foreach (var row in response)
        {
            row.GroundTruthUri = $"https://example.test/{row.GroundTruthUri}";
        }
        Assert.True(JToken.DeepEquals(sourceBefore, JArray.FromObject(results)));
    }

    [Fact]
    public void AggregateSetByEachResult_FailedReductionDoesNotPartiallyRewriteSourceMetrics()
    {
        var experiment = CreateRetrievalExperiment(AggregateFunctions.Average);
        experiment.Results![0].Metrics = new()
        {
            ["cost"] = new Metric { Value = 2m },
            ["retrieval"] = experiment.Results[0].Metrics!["retrieval"],
        };
        var sourceBefore = JArray.FromObject(experiment.Results);

        var error = Assert.Throws<HttpException>(() => experiment.AggregateSetByEachResult("set-a"));

        Assert.Equal(400, error.StatusCode);
        Assert.Contains("no compatible aggregate function", error.Message);
        Assert.True(JToken.DeepEquals(sourceBefore, JArray.FromObject(experiment.Results)));
    }

    [Fact]
    public void AggregateSet_AverageMetricIncludesVariationAndRange()
    {
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            MetricDefinitions = new Dictionary<string, MetricDefinition>
            {
                ["score"] = new MetricDefinition
                {
                    Name = "score",
                    AggregateFunction = AggregateFunctions.Average,
                },
            },
            Results =
            [
                CreateResult("set-a", 10m),
                CreateResult("set-a", 20m),
                CreateResult("set-a", 40m),
            ],
        };

        var result = experiment.AggregateSet("set-a");

        Assert.NotNull(result?.Metrics);
        var metric = result.Metrics["score"];
        Assert.Equal(3, metric.Count);
        Assert.Equal(70m / 3m, metric.Value);
        Assert.Equal(30m, metric.Range);
        Assert.Equal(10m, metric.RangeMin);
        Assert.Equal(40m, metric.RangeMax);
        Assert.Equal(metric.StdDev!.Value / Math.Abs(metric.Value!.Value), metric.CoefficientOfVariation);
    }

    [Fact]
    public void AggregateSet_ZeroAverageOmitsCoefficientOfVariation()
    {
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            MetricDefinitions = new Dictionary<string, MetricDefinition>
            {
                ["score"] = new MetricDefinition
                {
                    Name = "score",
                    AggregateFunction = AggregateFunctions.Average,
                },
            },
            Results =
            [
                CreateResult("set-a", -1m),
                CreateResult("set-a", 1m),
            ],
        };

        var result = experiment.AggregateSet("set-a");

        Assert.NotNull(result?.Metrics);
        var metric = result.Metrics["score"];
        Assert.Equal(0m, metric.Value);
        Assert.Null(metric.CoefficientOfVariation);
        Assert.Equal(2m, metric.Range);
        Assert.Equal(-1m, metric.RangeMin);
        Assert.Equal(1m, metric.RangeMax);
    }

    [Fact]
    public void AggregateSet_AverageByRefWeightsRefsEqually()
    {
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            MetricDefinitions = CreateDefinitions("score", AggregateFunctions.AverageByRef),
            Results =
            [
                CreateResult("set-a", "ref-1", 10m),
                CreateResult("set-a", "ref-2", 20m),
                CreateResult("set-a", "ref-2", 30m),
                CreateResult("set-a", "ref-2", 40m),
            ],
        };

        var metric = experiment.AggregateSet("set-a")!.Metrics!["score"];

        Assert.Equal(20m, metric.Value);
        Assert.Equal(2, metric.Count);
        Assert.Equal(2, metric.UniqueRefs);
        Assert.Equal(10m, metric.RangeMin);
        Assert.Equal(30m, metric.RangeMax);
    }

    [Theory]
    [InlineData(AggregateFunctions.Precision, 0.75)]
    [InlineData(AggregateFunctions.Recall, 0.6)]
    [InlineData(AggregateFunctions.F1, 0.6666666666666666)]
    [InlineData(AggregateFunctions.MicroPrecision, 0.75)]
    [InlineData(AggregateFunctions.MicroRecall, 0.6)]
    [InlineData(AggregateFunctions.MicroF1, 0.6666666666666666)]
    public void AggregateSet_RetrievalMetricUsesMicroAggregation(
        AggregateFunctions aggregateFunction,
        double expected)
    {
        var experiment = CreateRetrievalExperiment(aggregateFunction);

        var metric = experiment.AggregateSet("set-a")!.Metrics!["retrieval"];

        Assert.Equal(2, metric.Count);
        Assert.Equal((decimal)expected, metric.Value!.Value, 14);
    }

    [Theory]
    [InlineData(AggregateFunctions.MacroPrecision, 0.8333333333333333)]
    [InlineData(AggregateFunctions.MacroRecall, 0.5833333333333333)]
    [InlineData(AggregateFunctions.MacroF1, 0.6666666666666666)]
    public void AggregateSet_RetrievalMetricUsesMacroAggregationAcrossRefs(
        AggregateFunctions aggregateFunction,
        double expected)
    {
        var experiment = CreateRetrievalExperiment(aggregateFunction);

        var metric = experiment.AggregateSet("set-a")!.Metrics!["retrieval"];

        Assert.Equal(2, metric.Count);
        Assert.Equal((decimal)expected, metric.Value!.Value, 14);
    }

    [Fact]
    public void AggregateSet_F1SupportsClassificationValues()
    {
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            MetricDefinitions = CreateDefinitions("classification_f1", AggregateFunctions.F1),
            Results =
            [
                CreateClassificationResult("ref-1", "t+"),
                CreateClassificationResult("ref-1", "f+"),
                CreateClassificationResult("ref-2", "f-"),
            ],
        };

        var metric = experiment.AggregateSet("set-a")!.Metrics!["classification_f1"];

        Assert.Equal(0.5m, metric.Value);
    }

    [Fact]
    public void AggregateSet_RejectsAccuracyForRetrievalValues()
    {
        var experiment = CreateRetrievalExperiment(AggregateFunctions.Accuracy);

        var exception = Assert.Throws<HttpException>(() => experiment.AggregateSet("set-a"));

        Assert.Contains("requires classification values", exception.Message);
    }

    [Fact]
    public void AggregateSet_RejectsMixedRetrievalAndNumericValues()
    {
        var experiment = CreateRetrievalExperiment(AggregateFunctions.Precision);
        experiment.Results!.Add(new Result
        {
            Set = "set-a",
            Ref = "ref-3",
            Metrics = new Dictionary<string, Metric>
            {
                ["retrieval"] = new() { Value = 1m },
            },
        });

        var exception = Assert.Throws<HttpException>(() => experiment.AggregateSet("set-a"));

        Assert.Contains("must consistently use", exception.Message);
    }

    [Fact]
    public void AggregateSet_PreservesClassificationAggregationWithNumericHistory()
    {
        var experiment = new Experiment
        {
            Name = "exp",
            Hypothesis = "test",
            MetricDefinitions = CreateDefinitions("precision", AggregateFunctions.Precision),
            Results =
            [
                new Result
                {
                    Set = "set-a",
                    Ref = "ref-1",
                    Metrics = new Dictionary<string, Metric>
                    {
                        ["precision"] = new() { Classification = "t+" },
                    },
                },
                new Result
                {
                    Set = "set-a",
                    Ref = "ref-2",
                    Metrics = new Dictionary<string, Metric>
                    {
                        ["precision"] = new() { Value = 0.5m },
                    },
                },
            ],
        };

        var metric = experiment.AggregateSet("set-a")!.Metrics!["precision"];

        Assert.Equal(1m, metric.Value);
        Assert.Equal(2, metric.Count);
        Assert.Equal(1, metric.UniqueRefs);
    }

    private static void AssertIterationReadPreservesSourceAndAggregates(
        Experiment experiment, string metricName, decimal?[] expectedValues)
    {
        var sourceBefore = JArray.FromObject(experiment.Results!);
        var definitionsBefore = JObject.FromObject(experiment.MetricDefinitions!);
        var aggregateBefore = JObject.FromObject(experiment.AggregateSet("set-a")!.Metrics!);
        var perRefBefore = JObject.FromObject(experiment.AggregateSetByRef("set-a")!
            .ToDictionary(pair => pair.Key, pair => pair.Value.Metrics));

        var iterations = experiment.AggregateSetByEachResult("set-a")!.ToList();
        var firstResponse = JArray.FromObject(iterations);

        Assert.Equal(expectedValues, iterations.Select(row => row.Metrics![metricName].Value));
        Assert.True(JToken.DeepEquals(sourceBefore, JArray.FromObject(experiment.Results!)));
        Assert.True(JToken.DeepEquals(definitionsBefore, JObject.FromObject(experiment.MetricDefinitions!)));
        Assert.True(JToken.DeepEquals(aggregateBefore, JObject.FromObject(experiment.AggregateSet("set-a")!.Metrics!)));
        Assert.True(JToken.DeepEquals(perRefBefore, JObject.FromObject(experiment.AggregateSetByRef("set-a")!
            .ToDictionary(pair => pair.Key, pair => pair.Value.Metrics))));
        Assert.True(JToken.DeepEquals(firstResponse, JArray.FromObject(experiment.AggregateSetByEachResult("set-a")!)));
        Assert.True(JToken.DeepEquals(sourceBefore, JArray.FromObject(experiment.Results!)));
    }

    private static Result CreateResult(string set, decimal value) => new()
    {
        Set = set,
        Created = DateTime.UtcNow,
        Metrics = new Dictionary<string, Metric>
        {
            ["score"] = new() { Value = value },
        },
    };

    private static Result CreateResult(string set, string reference, decimal value) => new()
    {
        Set = set,
        Ref = reference,
        Created = DateTime.UtcNow,
        Metrics = new Dictionary<string, Metric>
        {
            ["score"] = new() { Value = value },
        },
    };

    private static Experiment CreateRetrievalExperiment(AggregateFunctions aggregateFunction) => new()
    {
        Name = "exp",
        Hypothesis = "test",
        MetricDefinitions = CreateDefinitions("retrieval", aggregateFunction),
        Results =
        [
            CreateRetrievalResult(
                "ref-1",
                ["A", "B", "D"],
                ["B", "C", "D"]),
            CreateRetrievalResult(
                "ref-2",
                ["X"],
                ["X", "Y"]),
        ],
    };

    private static Dictionary<string, MetricDefinition> CreateDefinitions(
        string name,
        AggregateFunctions aggregateFunction) => new()
        {
            [name] = new MetricDefinition
            {
                Name = name,
                AggregateFunction = aggregateFunction,
            },
        };

    private static Result CreateRetrievalResult(
        string reference,
        List<string> found,
        List<string> expected) => new()
        {
            Set = "set-a",
            Ref = reference,
            Metrics = new Dictionary<string, Metric>
            {
                ["retrieval"] = new()
                {
                    Retrieval = new RetrievalValue
                    {
                        Found = found,
                        Expected = expected,
                    },
                },
            },
        };

    private static Result CreateClassificationResult(string reference, string classification) => new()
    {
        Set = "set-a",
        Ref = reference,
        Metrics = new Dictionary<string, Metric>
        {
            ["classification_f1"] = new() { Classification = classification },
        },
    };
}
