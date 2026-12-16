---
applyTo: "catalog/models/Experiment.cs,catalog/models/AddResultRequest.cs,catalog/controllers/ResultsController.cs,catalog/services/AggregateFunctionValidator.cs,catalog/services/ExperimentService.cs,catalog/services/AnalysisService.cs,formal/tla/reduce-filter/**"
---

# Reduce and Filter contracts are formally modelled

`formal/tla/reduce-filter/` holds two TLA+ models, which `make formal` checks in CI:

- `ReduceOrder.tla`: how one compare or meaningful-tags request aggregates
  metrics across groups (baselines, target, sets, refs)
- `TagFilter.tla`: the include/exclude tag predicate in `Filter`

Code review must flag a pull request that changes any of the following without a
matching update to the models or `expected.txt`, or an explanation in the PR
description:

- `Reduce`, `ResolveAggregateFunction`, `ReduceAsAverage`, or any `TryReduceAs*`
  method in `Experiment.cs`. This covers the resolution order, the classification
  and retrieval checks, and any write to a shared `MetricDefinition`, including
  `definition.AggregateFunction`.
- `AggregateFunctionValidator`, or a new caller of `Reduce` or `Aggregate` in
  `ExperimentService` or `AnalysisService` that does not run the validator over
  every group it compares.
- `Filter` in `Experiment.cs`. This covers the branch order, the set-level note
  and ref-less guards, and how include and exclude combine.
- The result shapes that `ResultsController.Add` accepts (ref, metrics, annotations).
- `IsClassificationOrRetrieval`, `namesIndicatingClassification`, or
  `AddResultRequest` changes affecting function resolution or accepted metric shapes.

Also flag:

- `formal/tla/reduce-filter/code.fingerprint` updated with no model change while
  the behavior above changed. A fingerprint refresh alone means the author asserts
  the models are still accurate, so ask them to say why.
- Any `expected.txt` entry changed. `reduce_3` fails on purpose to prove the
  validator is reachable. `reduce_4` and `filter_1` to `filter_3` fail on purpose:
  they replay the pre-fix bugs (#184 to #186) under `Legacy = TRUE`.
