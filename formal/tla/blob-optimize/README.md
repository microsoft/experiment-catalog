# TLA+ model: experiment blob optimize

A model of `AzureBlobStorageService.OptimizeExperimentAsync` racing with
`AddStorageRecord` (AddResult / AddStatistics). TLC tries every interleaving
of individual Azure Storage calls and reports a step-by-step counterexample
when a property fails.

## Run

Requires Java 11+ and Python 3. The script downloads a pinned, checksum-verified
`tla2tools.jar` (v1.7.4) into `.tools/` (gitignored).

```bash
make formal                                       # CI gate, from the repo root
./run.sh                                          # summary of all models (~10 s)
./run.sh 1_lost_write | python3 pretty_trace.py   # one condensed counterexample
```

## What is modelled

| Actor     | Steps (one Azure call each)                                                                                    |
| --------- | -------------------------------------------------------------------------------------------------------------- |
| Writer    | `Exists(-optimizing)` → 409, `Exists(src)` → 404, `AppendBlock(src)`                                           |
| Optimizer | `Create(opt)`, read `src`, `AppendBlock(opt)`×n, `Delete(src)`, `Create(src)`, read `opt`, `AppendBlock(src)`×n, `Delete(opt)` |
| Abort     | Crash, pod restart, or any exception mid-optimize; the next maintenance cycle may retry                         |

Properties:

- **NoDataLoss**: every existing record and every acknowledged write is in `src` or `opt` at all times.
- **HeaderFirst**: the first line of `src` is the experiment header (otherwise `LoadExperimentAsync` throws).
- **ConsistentWhenIdle**: when nothing is running, the experiment is loadable and complete.
- **NoSpurious404**: AddResult never says "experiment not found" for an experiment that exists.

## Results

Each bug model is tracked by an issue and listed in `expected.txt`.

| Model              | Setup                         | Result                                                                                                          |
| ------------------ | ----------------------------- | --------------------------------------------------------------------------------------------------------------- |
| `0_sanity`         | 1 optimizer, no writers/crash | PASS: the protocol is correct when it runs alone                                                                 |
| `1_lost_write` ([#176](https://github.com/microsoft/experiment-catalog/issues/176))     | 1 writer + 1 optimizer        | Write appended after the optimizer's read is acknowledged (200), then deleted with `src`                        |
| `2_corrupt_header` ([#177](https://github.com/microsoft/experiment-catalog/issues/177)) | 1 writer + 1 optimizer        | Write lands in the freshly recreated empty `src`; the file now starts with a result, so the experiment can no longer load |
| `3_spurious_404` ([#178](https://github.com/microsoft/experiment-catalog/issues/178))   | 1 writer + 1 optimizer        | Writer sees `src` deleted mid-optimize and returns 404 "experiment not found"                                    |
| `4_crash_strands` ([#179](https://github.com/microsoft/experiment-catalog/issues/179))  | 1 crash, no writers           | Crash after `Delete(src)`: data only in `-optimizing.jsonl`, which `GetExperimentsAsync` skips; experiment vanishes permanently and writes get 409 |
| `5_retry_wipes` ([#180](https://github.com/microsoft/experiment-catalog/issues/180))    | 1 crash + retry               | Crash during copy-back leaves a partial `src`; the retry's unconditional `Create(opt)` truncates the only full copy |
| `6_two_replicas` ([#181](https://github.com/microsoft/experiment-catalog/issues/181))   | 2 optimizers                  | `MaintenanceLock` is in-process only; replica 2's `Create(opt)` truncates replica 1's copy after `src` was deleted |

## Fidelity notes and limits

- The optimizer's read is modelled as an atomic snapshot. That matches blobs that
  fit in one `OpenReadAsync` buffer. For larger blobs a concurrent append should
  make the read fail on its ETag check and abort the optimize before `Delete(src)`,
  which narrows trace 1 but does not affect traces 2 to 6.
- `ShouldBlobBeOptimizedAsync` only optimizes experiments that have been idle for
  `MINUTES_TO_BE_IDLE`. That makes writer races (1 to 3) rare, not impossible: one
  write arriving during the optimize is enough. Traces 4 and 5 need no race, only
  a crash or exception at the wrong step.
- Trace 5 needs the copy-back to span more than one block (blobs over 4 MB).
  Trace 6 needs two optimizers on the same experiment at once: two replicas with
  maintenance enabled, or the manual `PUT /optimize` endpoint (which takes no lock)
  overlapping another manual call or background maintenance on a single instance.
- Each record is modelled as its own block. Real `CopyAsync` batches records into
  4 MB blocks, which only removes some interleavings and cannot hide the traces above.

## CI

The `Harness CI` workflow runs `make formal`, which calls `./run.sh --check`. It fails when:

1. **A model's result differs from `expected.txt`.** Bug models are expected to
   fail today. If your change fixes one, update its entry to `PASS` in the same PR.
   If a passing model starts failing, your change introduced a regression.
2. **The modelled C# changed.** `fingerprint.py` hashes the members listed in its
   `MODELLED` table (whitespace-insensitive) and compares them with `code.fingerprint`.

### When CI fails

- Result mismatch: run `./run.sh <model> | python3 pretty_trace.py` to see the trace.
  Fix the code, or update `BlobOptimize.tla` and `expected.txt` if the protocol
  intentionally changed.
- Fingerprint mismatch: check whether the change affects the protocol (blob
  creates, deletes, appends, existence checks, ordering, locking, or error
  handling). If it does, update `BlobOptimize.tla` to match. Then run
  `python3 fingerprint.py --update` and commit `code.fingerprint`. Say in the PR
  description whether the model needed changes; reviewers will look for it.

If you add a model, add an `MC_<name>.cfg` and an `expected.txt` entry. If the
model covers more C#, add it to `MODELLED` in `fingerprint.py`.

## Next step

Model a candidate fix (for example a blob lease held by the optimizer, conditional
`If-None-Match: *` creates, and a recovery path that restores `src` from a stranded
`-optimizing` blob) and check that all models pass.
