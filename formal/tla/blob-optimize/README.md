# TLA+ model: experiment blob compaction

A model of the lease-protected, recoverable compaction in
`catalog/services/AppendBlobCompaction.cs` (introduced by #191) racing with
result writers, experiment readers, the recovery scan, and other compactors.
TLC tries every interleaving of individual Azure Storage calls and reports a
step-by-step counterexample when a property fails.

## Run

Requires Java 11+ and Python 3. The script downloads a pinned, checksum-verified
`tla2tools.jar` (v1.7.4) into `.tools/` (gitignored).

```bash
make formal                                        # CI gate, from the repo root
./run.sh                                           # summary of all models (~30 s)
./run.sh 7_stale_owner | python3 pretty_trace.py   # one condensed counterexample
```

## What is modelled

Blobs: the experiment `<exp>.jsonl` (`src`), the control blob
`.compaction/<exp>-compaction.json` (`ctl`: phase, `LeaseIds`, `RecoveryName`,
`RecoveryETag`, `RetiredCopies`, plus its 60 s control lease), and recovery
copies `<exp>-optimizing-<guid>.jsonl` (`rb`). Each action is one Azure call.

| Actor     | Steps                                                                                                                                                  |
| --------- | ------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Compactor | `RunAsync`: create control blob, acquire control lease, read state, then by phase: cleanup, fence source (`LeaseIds` history, acquire or change lease), prepare (validate header, new recovery copy, copy, verify), restore (truncate under lease, copy back, verify), release, complete, cleanup |
| Recoverer | `RecoverCompactionsAsync` → `RunAsync(recoveryOnly)`, on every maintenance loop, for control blobs not complete or with cleanup pending                       |
| Writer    | `AddStorageRecord`: `EnsureAvailableAsync` (409 unless complete), `Exists` (404), `AppendBlock` without a lease (leased → 409)                        |
| Reader    | `LoadExperimentAsync`: `EnsureAvailableAsync`, `GetProperties` (locked → 409), download                                                               |
| Abort     | An exception (the `finally` releases the control lease) or a crash (it does not), after any step, so lost responses are covered                       |
| Expire    | The control lease expires. With a live owner this is a stalled process (GC pause, VM freeze, delayed request); bounded by `MaxStale`                   |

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
| `7_stale_owner`    | 2 compactors + recovery, 1 stall           | **RecoversWhenQuiescent violated**: [#192](https://github.com/microsoft/experiment-catalog/issues/192) |
| `8_orphan_copy`    | 2 compactors + recovery, 1 stall           | **NoOrphanCopies violated**: [#193](https://github.com/microsoft/experiment-catalog/issues/193) |

### 7: a stalled owner's late source lease bricks the experiment (#192)

1. O1 holds the control lease, saves `LeaseIds=[L1]`, and sends `Acquire(L1)` on the source.
2. O1 stalls for more than 60 s (or the request is delayed in flight). Its control lease expires.
3. O2 takes the control lease, fences with L2 (the source is still unleased), and runs the full compaction through release and `Complete`.
4. O1's `Acquire(L1)` now lands on the unleased source and succeeds with an infinite lease.
5. O1's next save fails on the control lease, so O1 exits without releasing the source.

The source is now leased with L1 while the phase is `complete`. The recovery
scan skips it (complete, no cleanup pending). Readers and writers get 409; a
manual optimize starts a new state with `LeaseIds=[]` and cannot change the
lease, so it returns Conflict. Because `GetExperimentsAsync` loads every
experiment, the whole project listing also returns 409. Only breaking the lease
by hand recovers it. A variant leaves phase `restored` with the same orphaned
lease. Possible fixes: treat a locked source under phase `complete` (while
holding the control lease) as orphaned and break it, keep the full lease
history, or have the recovery scan check the source lease state.

### 8: a stalled owner recreates a deleted recovery copy (#193)

O1 picks recovery name R1 and stalls before `CreateAsync(R1)`. O2 takes over,
retires R1, finishes, and cleanup deletes R1. O1's delayed create then succeeds
(`IfNoneMatch=*` holds because R1 is gone), and its copy fails on the source
ETag. R1 is no longer in the control blob, so nothing deletes it. This is a
storage leak only: no data loss and no availability impact.

## Fidelity notes and limits

- Both counterexamples need a live owner to lose its 60 s control lease (a stall
  over 60 s, or a request delayed in flight that long). The heartbeat renews every
  20 s and cancels the run when renewal fails, but cancellation does not recall a
  request already sent. These are rare, but the damage in model 7 is permanent.
- Records are modelled one per block; real `CopyAsync` batches into 4 MiB blocks,
  which only removes interleavings. Hash and length verification is modelled as
  content equality.
- The 409 that `GetExperimentsAsync` returns while any experiment is mid-compaction
  is availability by design and is not modelled.
- Not modelled: an experiment whose header is already invalid. A manual optimize
  leaves it leased in `preparing`, but the experiment could not load anyway.
- Lease IDs, control tokens, and recovery names come from a finite pool
  (`MaxIds`). Recoverers stop starting when fewer than 3 IDs remain, so a
  counterexample is never caused by the pool running out; read every trace before
  believing it.

## CI

`make ci` (and the `Harness CI` workflow) runs `make formal`, which calls `./run.sh --check`.
It fails when:

1. **A model's result differs from `expected.txt`.** Bug models are expected to
   fail until their issue is fixed. If your change fixes one, update its entry to `PASS` in the same PR.
   If a passing model starts failing, your change introduced a regression.
2. **The modelled C# changed.** `fingerprint.py` hashes the members listed in its
   `MODELLED` table (whitespace-insensitive) and compares them with `code.fingerprint`.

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
