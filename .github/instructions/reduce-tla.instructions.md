---
applyTo: "catalog/models/Experiment.cs,catalog/services/AggregateFunctionValidator.cs,catalog/services/ExperimentService.cs,catalog/services/AnalysisService.cs,formal/tla/reduce/**"
---

# Metric reduction contracts are formally modelled

`formal/tla/reduce/ReduceOrder.tla` models how one compare or meaningful-tags
request aggregates metrics across groups (baselines, target, sets, refs).
`make formal` checks it in CI.

Code review must flag a pull request that changes any of the following without a
matching update to the model or `expected.txt`, or an explanation in the PR
description:

- `Reduce`, `ResolveAggregateFunction`, `ReduceAsAverage`, or any `TryReduceAs*`
  method in `Experiment.cs`. This covers the resolution order, the classification
  and retrieval checks, and any write to a shared `MetricDefinition`, including
  `definition.AggregateFunction`.
- `AggregateFunctionValidator`, or a new caller of `Reduce` or `Aggregate` in
  `ExperimentService` or `AnalysisService` that does not run the validator over
  every group it compares.
- How `ExperimentService` or `AnalysisService` share one `MetricDefinitions`
  dictionary across baselines, targets, and sets.

Also flag:

- `formal/tla/reduce/code.fingerprint` updated with no model change while the
  behavior above changed. A fingerprint refresh alone means the author asserts
  the model is still accurate, so ask them to say why.
- Any `expected.txt` entry changed. `reduce_3` and `reduce_4` fail on purpose: one
  proves the validator is reachable, the other replays the pre-#195 bug (#184).
