# TLA+ model: metric reduction contracts

`ReduceOrder.tla` models how one compare or meaningful-tags request aggregates
metrics across groups (project baseline, experiment baseline, comparison target,
sets, refs). It covers `Experiment.Reduce`, `ResolveAggregateFunction`, the
`TryReduceAs*` chain, and `AggregateFunctionValidator`. The model states the
intended contract as invariants. TLC checks them exhaustively over every
assignment of value shapes to groups and every order in which the groups are
reduced.

The model was written to confirm [#184](https://github.com/microsoft/experiment-catalog/issues/184):
`Reduce` wrote the first inferred function back into the shared
`MetricDefinitions`, so aggregates depended on evaluation order. #195 fixed it.
The model now describes the fixed code. It also keeps the old behavior behind
`Legacy = TRUE` as a mutation check, which proves the invariants would catch that
regression.

## Run

Requires Java 11+ and Python 3. The script downloads a pinned, checksum-verified
`tla2tools.jar` (v1.7.4) into `.tools/`, which is gitignored.

```bash
make formal                           # CI gate, from the repo root
./run.sh                              # summary of all models (~5 s)
./run.sh reduce_4_legacy_writeback    # one model with its full trace
```

The first line of each `MC_<name>.cfg` (`\* MODULE <Name>`) selects the module
that `run.sh` checks.

## What is modelled

Each `(group, key)` pair holds values of one shape: numeric (`num`) or
classification (`cls`). A classification shape is only allowed on keys whose name
permits a label (`accuracy`, `precision`), as in `AddResultRequest`.

- `Resolve` mirrors `ResolveAggregateFunction`:
  - A non-`Default` stored function wins.
  - Otherwise the function is inferred from the key name and the value shape.
- `Apply` abstracts the result to `ok`, `null`, or `zero`:
  - `null`: Average over labels.
  - `zero`: Accuracy or Precision over numbers, because `DivBy` returns 0 for 0/0.
- `Conflict` mirrors `AggregateFunctionValidator.Validate`: one metric resolves
  to two different functions across the groups. A conflicting request is
  rejected (HTTP 400) and aggregates nothing.

Invariants:

- **OrderIndependent**: every reduced group equals the result of reducing it
  alone with the stored definitions.
- **DefinitionsUnchanged**: `Reduce` leaves the shared definitions as loaded.
- **NoSilentMismatch**: with no stored definition, an accepted request never
  reports the `null` or `zero` that comes from applying the wrong function to a
  value shape.

## Results

| Model                           | Setup                                              | Result |
| ------------------------------- | -------------------------------------------------- | ------ |
| `reduce_0_homogeneous`          | 3 groups, one shape per key, no definitions        | PASS |
| `reduce_1_mixed_shapes`         | 3 groups, mixed shapes, no definitions             | PASS. Was **OrderIndependent** violated before #195 ([#184](https://github.com/microsoft/experiment-catalog/issues/184)) |
| `reduce_2_explicit_definitions` | 3 groups, mixed shapes, explicit definitions       | PASS. May still be `null`/`zero` when data doesn't fit the configured function; that is by design |
| `reduce_3_validator_fires`      | 2 groups, mixed shapes, no definitions             | **NeverRejected** violated on purpose: shows the validator is reachable, so `reduce_1` does not pass vacuously |
| `reduce_4_legacy_writeback`     | as `reduce_1`, `Legacy = TRUE` (pre-#195 code)      | **OrderIndependent** violated on purpose: the #184 counterexample. Reducing a numeric group first locks `accuracy` to Average, so a later classification group yields `null` |

The #184 counterexample was reproduced against the pre-#195 C# with xUnit, and
the same test passes on the fixed code.

## Fidelity notes and limits

- Metric values are abstracted to their shape and outcome (`ok`/`null`/`zero`), not
  their numbers. The model shows *which* function runs, not the aggregate value.
- Recall and F1 follow the same path as Precision and are not modelled separately.
  Cost, Count, Macro, AverageByRef, and retrieval metrics are not modelled.
- Each `(group, key)` pair has a single value shape. A group that mixes shapes
  for one key is outside the model.
- The model assumes every group a request aggregates is also passed to the
  validator. The code review instructions in
  `.github/instructions/reduce-tla.instructions.md` ask reviewers to check that
  for new callers. The model does not verify it.
- The model has no time or concurrency. Definitions are loaded fresh from storage
  for each request.

## CI

The `Harness CI` workflow runs `make formal`, which calls `./run.sh --check`. It
fails when:

1. **A model's result differs from `expected.txt`.** If a passing model starts
   failing, your change introduced a regression.
2. **The modelled C# changed.** `fingerprint.py` hashes the members listed in its
   `MODELLED` table (whitespace-insensitive) and compares them with `code.fingerprint`.

### When CI fails

- Result mismatch: run `./run.sh <model>` to see the trace. Then either fix the
  code, or update the model and `expected.txt` if the contract intentionally changed.
- Fingerprint mismatch: check whether the change affects function resolution, any
  write to a shared `MetricDefinition`, or the validator. If it does, update the
  model to match. Then run `python3 fingerprint.py --update` and commit
  `code.fingerprint`. In the PR description, say whether the model needed changes.

To add a model, create an `MC_<name>.cfg` with a `\* MODULE <Name>` first line and
add an entry to `expected.txt`.
