---
name: reduce-filter-tla
description: "Check a change to metric aggregation or tag filtering against the TLA+ models in formal/tla/reduce-filter, and bring the models back in line with the code when they drift. Use when `make formal` or `make ci` fails on the reduce-filter step, when its code fingerprint does not match, or before changing Experiment.Reduce, ResolveAggregateFunction, TryReduceAs*, ReduceAsAverage, AggregateFunctionValidator, Experiment.Filter, or the result shapes ResultsController.Add accepts."
---

# Verify Reduce and Filter contracts with TLA+

Goal: Keep the Reduce and Filter models aligned with the covered C#.

Success means: Fixed-code models pass, mutation and non-vacuity checks produce
their named violations, and the reviewed code fingerprint matches.

Stop when: `make formal` passes and the PR description says which drift case
applied and why.

`formal/tla/reduce-filter/` holds two models. Neither has concurrency: TLC
enumerates every input and evaluation order instead.

- `ReduceOrder.tla`: one compare or meaningful-tags request aggregating metrics
  across baselines, target, sets, and refs. The model checks every assignment of
  value shapes (numeric, classification) to groups and every reduction order.
- `TagFilter.tla`: the include/exclude predicate in `Filter`, over every result
  shape the API accepts, every tag-to-ref assignment, and every selection.

## The promises

| Property                             | In plain words                                                                    | Harm when broken                                  |
| ------------------------------------ | --------------------------------------------------------------------------------- | ------------------------------------------------- |
| `OrderIndependent`                   | A group's aggregate equals reducing it alone.                                     | Comparison numbers depend on load order (#184).   |
| `DefinitionsUnchanged`               | `Reduce` never writes to the shared `MetricDefinitions`.                          | One group's data changes another's function.      |
| `NoSilentMismatch`                   | Without a stored definition, a wrong-function `null`/`0` is never reported; 400.  | Silent nulls or zeros in comparisons.             |
| `ExcludedRefRemoved`                 | No result for an excluded ref survives.                                           | Excluded refs leak into by-ref views (#185).      |
| `IncludeOnlyTagged`                  | Under include tags, every surviving result with a ref is tagged.                  | Untagged refs leak in (#185).                     |
| `ExcludeOnlyRemovesTagged`           | Exclude-only filtering removes only results whose ref is excluded.                | Unrelated results vanish (#186).                  |
| `SetNotesKept`                       | A set-level note (no ref, annotations only) bypasses tag filters.                 | Set notes disappear under any filter.             |
| `RefLessMetricsOnlyDroppedByInclude` | A ref-less result with metrics is dropped exactly when include tags are selected. | Set-level metrics shown or hidden inconsistently. |

## Coverage record

`formal/tla/reduce-filter/fingerprint.py` (`MODELLED`) hashes each covered member,
including whitespace and comments. `code.fingerprint` holds the hashes at the last sync.

| C#                                                                          | Model                             |
| --------------------------------------------------------------------------- | --------------------------------- |
| `Experiment.ResolveAggregateFunction`, `TryReduceAs*`, `ReduceAsAverage`    | `Resolve`, `Apply` in ReduceOrder |
| `Experiment.IsClassificationOrRetrieval`, `namesIndicatingClassification`, `AddResultRequest.cs` | `Resolve`, `KindsOf` input shapes |
| `Experiment.Reduce`                                                         | `Step`, `Reduce(g)`               |
| `AggregateFunctionValidator.cs`                                             | `Conflict`, `rejected`            |
| `Experiment.Filter` (tag branches only, not the `refs` boundary)            | `Keep` in TagFilter               |
| `ResultsController.Add` (which ref/metrics/annotations shapes are accepted) | `Accepted`                        |

**Sync commit:** `8c4966e` (main including #195, #196, and #197). Move this
forward only after you confirm the models describe the covered code at the new
commit, in the same change that runs `fingerprint.py --update`.

## Run

```bash
make formal                                                        # gate
formal/tla/reduce-filter/run.sh                                    # every model with its result
formal/tla/reduce-filter/run.sh filter_1_legacy_excluded_annotation  # one model with its trace
python3 formal/tla/reduce-filter/fingerprint.py --check            # which covered members changed
```

## When the check fails

### The fingerprint does not match

Running `fingerprint.py --update` alone makes CI pass without checking the
models, so do it only at the end of these steps:

1. Run `fingerprint.py --check` to list the changed members, and read your diff
   for each one next to its model row above.
2. Decide which case applies:
   - **No effect.** Logging, names, comments, or refactors that keep the same
     resolution order, the same filter branch order and guards, the same accepted
     result shapes, and no write to a shared `MetricDefinition`.
   - **The model no longer describes the code.** For example: a new inference
     rule or a changed precedence in `ResolveAggregateFunction`; a write back to
     `definition.AggregateFunction`; a validator change; a reordered or new
     `Filter` branch; or a new accepted result shape. Edit the `.tla` from the
     code, with a `\*` comment naming the C# branch, before you rerun TLC.
   - **The contract changed on purpose.** Change a property only with evidence
     (issue, docs, tests), and give the old and new wording in the PR.
3. Run `make formal` and handle any mismatch as below.
4. Run `python3 formal/tla/reduce-filter/fingerprint.py --update`, move the sync
   commit above, and say in the PR description which case applied and why.

If the change adds a covered member, add it to `MODELLED` and to the coverage record.

### A model result does not match `expected.txt`

Print the trace and replay it against the real code with a small xUnit test.

- **The trace cannot happen in the code.** The model is wrong. Fix it and say what
  was wrong. Never weaken an invariant or shrink a bound to get a PASS.
- **The trace reproduces.** It is a bug. Fix the code, or open an issue with the
  trace and record the violated invariant against it in `expected.txt`.

### Keep the checks able to fail

- `reduce_4_legacy_writeback` and `filter_1` to `filter_3` set `Legacy = TRUE` and
  replay the pre-fix code. They must keep reporting their named violations.
- `reduce_3_validator_fires` must keep violating `NeverRejected`. That proves the
  validator is reachable, so `reduce_1_mixed_shapes` doesn't pass vacuously.
- When you change `Resolve` or `Keep`, update the `Legacy` branch only if the old
  behavior's description was wrong.

## Keep in step

`.github/instructions/reduce-filter-tla.instructions.md` tells code review to flag
a fingerprint refresh without a matching model change or explanation.
