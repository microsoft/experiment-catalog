# TLA+ model: experiment blob compaction

A model of the lease-protected, recoverable compaction in
`catalog/services/AppendBlobCompaction.cs` and `BlobCompactionOwnership.cs`
(introduced by #191 and fixed by #194) racing with
result writers, experiment readers, the recovery scan, and other compactors.
TLC explores the modelled storage-call interleavings and reports a
step-by-step counterexample when a property fails.

## Run

Requires Java 11+ and Python 3. The script downloads a pinned, checksum-verified
`tla2tools.jar` (v1.7.4) into `.tools/` (gitignored).

```bash
make formal                                        # CI gate, from the repo root
./run.sh                                           # summary of all models
./run.sh 9_skip_complete | python3 pretty_trace.py  # mutation counterexample
```

## What is modelled

Blobs: the experiment `<exp>.jsonl` (`src`), the control blob
`.compaction/<exp>-compaction.json` (`ctl`: phase, `LeaseIds`, `RecoveryName`,
`RecoveryETag`, `RetiredCopies`, and response ETag), and recovery
copies `.compaction/<exp>-optimizing-<guid>.jsonl` (`rb`). Ownership is a
separate account-wide 60 s lease on `$root/.experiment-catalog-compaction`;
`ctl.owner` represents that global lease, not a lease on the journal.

| Actor     | Steps                                                                                                                                                  |
| --------- | ------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Compactor | Acquire global ownership, `RunAsync`: create/read control blob, inspect even completed sources for orphan leases, cleanup, fence source (retained `LeaseIds` history), prepare, verify, restore under lease, verify, release, complete, cleanup |
| Recoverer | `RecoverProjectCompactionsAsync` visits every journal including completed ones, then `CleanupOrphansAsync` lists reserved-prefix copies, checks source availability, renews ownership, and deletes the listed generation by ETag |
| Writer    | `AddStorageRecord`: `EnsureAvailableAsync` (409 unless complete), `Exists` (404), `AppendBlock` without a lease (leased → 409)                        |
| Reader    | `LoadExperimentAsync` / `DownloadExperimentAsync`: `EnsureAvailableAsync`, `GetProperties` (locked → 409), ETag-conditioned download or ETag-keyed cache hit |
| Abort     | An exception (`DisposeAsync` releases global ownership) or a crash (it does not), after any step, covering calls that landed before the failure |
| Expire    | Global ownership expires under a crash or a live stalled process; bounded by `MaxStale`. An already-sent request can still land after expiry |

`SaveAsync` is **two steps**: ownership renewal, then `UploadAsync(IfMatch=ETag)`.
Expiry or another owner's save can occur between them. The response ETag is
kept in local `st.cver`; a stale journal write fails even if the source request
already landed. Source lease candidates survive successful fencing and new runs.

Properties:

- **NoDataLoss**: every existing record and every acknowledged write is in `src`, or in the recovery copy the control blob says recovery will restore.
- **HeaderFirst**: the first line of `src` is the experiment header.
- **NoSpurious404**: writers and readers never get 404 for an experiment that exists.
- **ReadsConsistent**: a successful read sees a loadable experiment with every write acknowledged before it started.
- **RecoversWhenQuiescent**: once nothing is running and recovery has nothing it can do, the experiment is available: unleased, phase complete, loadable, and complete.
- **NoOrphanCopies**: once quiescent, every recovery copy is tracked by the control blob for cleanup.

## Results

| Model              | Setup                                      | Result |
| ------------------ | ------------------------------------------ | ------ |
| `0_sanity`         | 1 compactor                                | PASS |
| `1_lost_write`     | 1 writer + 1 compactor                     | PASS: was [#176](https://github.com/microsoft/experiment-catalog/issues/176), fixed by #191 |
| `2_corrupt_header` | 1 writer + 1 reader + 1 compactor          | PASS: was [#177](https://github.com/microsoft/experiment-catalog/issues/177), fixed by #191 |
| `3_spurious_404`   | 2 writers + 1 reader + 1 compactor         | PASS: was [#178](https://github.com/microsoft/experiment-catalog/issues/178), fixed by #191 |
| `4_crash_strands`  | 1 reader + 1 compactor + recovery, 1 abort | PASS: was [#179](https://github.com/microsoft/experiment-catalog/issues/179), fixed by #191 |
| `5_retry_wipes`    | 1 writer + 2 runs + recovery, 1 abort      | PASS: was [#180](https://github.com/microsoft/experiment-catalog/issues/180), fixed by #191 |
| `6_two_replicas`   | 1 writer + 2 compactors                    | PASS: was [#181](https://github.com/microsoft/experiment-catalog/issues/181) and [#183](https://github.com/microsoft/experiment-catalog/issues/183), fixed by #191 |
| `7_stale_owner`    | 2 compactors + recovery, 1 stall           | PASS: [#192](https://github.com/microsoft/experiment-catalog/issues/192), fixed by #194 |
| `8_orphan_copy`    | 2 compactors + recovery, 1 stall           | PASS: [#193](https://github.com/microsoft/experiment-catalog/issues/193), fixed by #194 |
| `9_skip_complete` | Mutation: restore the old recovery scan phase filter | `RecoversWhenQuiescent` violated |
| `10_skip_sweep` | Mutation: disable orphan sweeping | `NoOrphanCopies` violated |
| `11_completion` | Negative witness: assert a compaction never completes | `NeverCompletes` violated, demonstrating reachability |

### Historical failure: late source lease (#192, fixed by #194)

1. O1 holds the control lease, saves `LeaseIds=[L1]`, and sends `Acquire(L1)` on the source.
2. O1 stalls for more than 60 s (or the request is delayed in flight). Its control lease expires.
3. O2 takes the control lease, fences with L2 (the source is still unleased), and runs the full compaction through release and `Complete`.
4. O1's `Acquire(L1)` now lands on the unleased source and succeeds with an infinite lease.
5. O1's next save fails on the control lease, so O1 exits without releasing the source.

Before #194, the source was leased with L1 while the phase was `complete`. The recovery
scan skips it (complete, no cleanup pending). Readers and writers get 409; a
manual optimize starts a new state with `LeaseIds=[]` and cannot change the
lease, so it returns Conflict. Because `GetExperimentsAsync` loads every
experiment, the whole project listing also returns 409. Only breaking the lease
by hand recovers it. A variant leaves phase `restored` with the same orphaned
lease. The fix retains the full lease history, inspects completed sources,
and scans completed journals. The current model 7 passes; mutation model 9
restores the phase-filtered scan and still finds an availability failure.

### Historical failure: late recovery copy (#193, fixed by #194)

O1 picks recovery name R1 and stalls before `CreateAsync(R1)`. O2 takes over,
retires R1, finishes, and cleanup deletes R1. O1's delayed create then succeeds
(`IfNoneMatch=*` holds because R1 is gone), and its copy fails on the source
ETag. R1 is no longer in the control blob, so nothing deletes it. This is a
storage leak only: no data loss and no availability impact. The fix puts new
copies under the reserved prefix and sweeps them after journal recovery with an
ETag condition and an unlocked-source check. Model 8 passes; mutation model 10
disables the sweep and still finds an orphan.

## Fidelity notes and limits

- The historical failures require a live owner to lose its 60 s ownership
  lease. Renewal and cancellation cannot recall an already-sent request.
- This is a bounded abstraction, not execution of the C# or a proof of all
  production behavior. It models one experiment under global ownership, not
  multi-project fairness, scheduler timing, or wall-clock recovery latency.
- Local steps, initial existence/create checks, verification reads, lease-ID
  iteration, and disposal are collapsed. Idle recovery scans are omitted;
  useful scans are repeatable. Each scan models one orphan candidate; later
  scans can collect further candidates. `RecoversWhenQuiescent` is a terminal
  invariant, not a temporal proof that a scan eventually runs.
- The reader collapses the properties check and conditioned download into one
  successful read; intervening changes may instead produce a conflict. Cache
  hits represent the version identified by the properties ETag, assuming cache
  files are not externally corrupted. Cache publication buffers a complete,
  conditioned download before making it available.
- Records are modelled one per block; real `CopyAsync` batches into 4 MiB blocks,
  with copy progress abstracted to one record per append. Hash and length
  verification is modelled as content equality.
- The 409 that `GetExperimentsAsync` returns while any experiment is mid-compaction
  is availability by design and is not modelled.
- Not modelled: an experiment whose header is already invalid. A manual optimize
  leaves it leased in `preparing`, but the experiment could not load anyway.
- Lease IDs, control tokens, and recovery names come from a finite pool
  (`MaxIds`). The stalled-owner scenarios use 24 IDs (increased from 12 to
    accommodate the retained history and extra recovery attempts).
    `IdBudgetSufficient` fails if the pool could prevent a needed recovery in
    those scenarios. Treat resource exhaustion as a model-bound failure, not a
    production bug; read every trace.

## CI

`make ci` (and the `Harness CI` workflow) runs `make formal`, which calls `./run.sh --check`.
It fails when:

1. **A model's result differs from `expected.txt`.** Bug models are expected to
   fail until their issue is fixed. If your change fixes one, update its entry to `PASS` in the same PR.
   If a passing model starts failing, your change introduced a regression.
2. **The modelled C# changed.** `fingerprint.py` hashes the members listed in its
   `MODELLED` table (as written, including whitespace and all overloads) and compares
   them with `code.fingerprint`. The whole ownership helper and the project
   recovery scanner are covered. Reader coverage includes the download and
   cache lookup/publication helpers that enforce the read-version assumption.

### When CI fails

The agent skill [`blob-compaction-tla`](../../../.agents/skills/blob-compaction-tla/SKILL.md)
has the full procedure, the coverage record, and the sync commit. In short:

- Result mismatch: run `./run.sh <model> | python3 pretty_trace.py` to see the trace.
  Fix the code, or update `BlobOptimize.tla` and `expected.txt` if the protocol
  intentionally changed.
- Fingerprint mismatch: check whether the change affects the protocol (blob
  creates, deletes, appends, existence checks, leases, ETags, control-blob
  phases, ordering, locking, or error handling). If it does, update `BlobOptimize.tla` to match. Then run
  `python3 fingerprint.py --update` and commit `code.fingerprint`. Say in the PR
  description whether the model needed changes; reviewers will look for it.

If you add a model, add an `MC_<name>.cfg` and an `expected.txt` entry. If the
model covers more C#, add it to `MODELLED` in `fingerprint.py`.

Fingerprint mismatch signals **possible drift**, not proof of semantic drift.
Hashing preserves comment-ending newlines and literal contents; even
formatting-only edits conservatively require review. The metadata setters'
shared `UpdateExperimentMetadataAsync` helper is covered too, including its
ETag condition and lease-contention handling. Metadata values and retry counts
are outside the model's content invariants; no TLA+ action changes are needed
for this coverage/hash correction because production semantics are unchanged.
CI exits nonzero; the coding agent follows the maintenance skill, maps every
covered change to the model, updates the model when semantics changed (or records
a no-effect rationale), then refreshes the fingerprint and reruns `make formal`.
The check never rewrites the specification automatically. Human review still
checks the code-to-model correspondence.
