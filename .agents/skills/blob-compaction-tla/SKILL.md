---
name: blob-compaction-tla
description: "Check a change to experiment blob compaction, appends, loads, or the recovery scan against the TLA+ model in formal/tla/blob-optimize, and bring the model back in line with the code when it drifts. Use when `make formal` or `make ci` fails on the TLA+ step, when the modelled code fingerprint does not match, or before changing AppendBlobCompaction, AddStorageRecord, LoadExperimentAsync, RecoverCompactionsAsync, MaintenanceLock, or the Optimize endpoint."
---

# Verify blob compaction with TLA+

`formal/tla/blob-optimize/BlobOptimize.tla` models experiment blob compaction
racing with result writers, readers, the recovery scan, and other compactors.
Each step in the model is one Azure Storage call in the C#. TLC tries every order
of those calls and reports a step-by-step counterexample when a property breaks.
`make ci` runs it. If you change covered code, CI fails until the model again
describes your code, or until you show that the change does not affect the protocol.

## The promises

| Property                | In plain words                                                                                            | Harm when broken                                      |
| ----------------------- | --------------------------------------------------------------------------------------------------------- | ----------------------------------------------------- |
| `NoDataLoss`            | Every existing record and every acknowledged write survives, in the source or the tracked recovery copy. | Results silently disappear.                           |
| `HeaderFirst`           | The first line of `<exp>.jsonl` is always the experiment header.                                         | The experiment can no longer load.                    |
| `NoSpurious404`         | Writers and readers never get 404 for an experiment that exists.                                         | Clients drop results or show "not found".             |
| `ReadsConsistent`       | A successful read is loadable and includes every write acknowledged before it started.                   | Comparisons run on missing data.                      |
| `RecoversWhenQuiescent` | Once nothing is running and recovery has nothing left to do, the experiment is available again.          | The experiment, and its project list, stay 409.       |
| `NoOrphanCopies`        | Once quiescent, every `-optimizing-*` copy is tracked for cleanup.                                       | Storage leaks.                                        |

## Coverage record

`formal/tla/blob-optimize/fingerprint.py` (`MODELLED`) hashes each covered member,
ignoring whitespace. `code.fingerprint` holds the hashes at the last sync.

| C#                                                                                                                                                          | Model actions                                                                                       |
| ----------------------------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------- |
| `AppendBlobCompaction.cs`: `RunAsync`, phases, `SaveAsync`, fencing, prepare, restore, verify, cleanup                                                       | `Start`, `EnsureCtl`, `Acquire`, `Read`, `Cl*`, `Rs*`, `F*`, `P*`, `R*`, `CSave`, `Abort`, `Expire` |
| `AppendBlobCompaction.EnsureAvailableAsync`                                                                                                                 | `WEnsure`, `REnsure`                                                                                |
| `AzureBlobStorageService`: `AddStorageRecord`, `AppendRecordAsync`, `AddExperimentAsync`, `SetExperimentDisplayAsync`, `SetBaselineForExperiment`           | `WEnsure`, `WExists`, `WAppend`                                                                     |
| `AzureBlobStorageService`: `LoadExperimentAsync`, `DownloadExperimentAsync`, the `-optimizing` filter in `GetExperimentsAsync`                              | `REnsure` and the reader actions after it                                                           |
| `AzureBlobStorageService.RecoverCompactionsAsync`                                                                                                           | `RecStart`, `RecoveryNeeded`                                                                        |
| `AzureBlobStorageService`: `OptimizeExperimentAsync`, `OptimizeAsync`; `ExperimentsController.Optimize`                                                     | `Start` (one compactor run)                                                                         |
| `MaintenanceLock.cs`, `AzureBlobStorageMaintenanceService.cs`                                                                                               | Which compactors and recoverers may overlap in each `MC_*.cfg`                                      |

**Sync commit:** `ed9ff1a` (merge of #191). Covered code is unchanged through
`49438be`. Move this forward only after you confirm that the model describes the
covered code at the new commit, in the same change that runs `fingerprint.py --update`.

## Bounds and assumptions

- Two initial records, one record per append block, and per model at most
  2 compactors, 1 recoverer, 2 writers, and 1 reader.
- At most 1 crash or exception (`MaxAborts`) and 1 control-lease expiry while
  its owner is still alive (`MaxStale`).
- Lease IDs and recovery names come from a pool of `MaxIds`. Recoverers stop
  starting when fewer than 3 remain, so the pool running out never causes a trace.
- Not covered: hash collisions, an experiment whose header is already invalid,
  the by-design 409 from `GetExperimentsAsync` during compaction, and any blob
  write outside the code in the coverage record.

## Run

Needs Java 11+ and Python 3. The first run downloads a pinned, checksum-verified
`tla2tools.jar`.

```bash
make formal                                                   # gate: results vs expected.txt, then fingerprint (~25 s)
formal/tla/blob-optimize/run.sh                               # every model with its result
formal/tla/blob-optimize/run.sh 4_crash_strands | python3 formal/tla/blob-optimize/pretty_trace.py
python3 formal/tla/blob-optimize/fingerprint.py --check       # which covered members changed
```

If the pstack `/statechart` skill is installed, use it to read a counterexample
as its shortest path in plain words, or to chart the states when a model passes.

## When the check fails

### The fingerprint does not match

You changed covered code. Running `fingerprint.py --update` alone makes CI pass
without checking the model, so do it only at the end of these steps:

1. Run `fingerprint.py --check` to list the changed members. Read your diff for
   each one next to its model actions in the coverage record.
2. Decide which case applies:
   - **No effect.** Logging, names, comments, or code that makes no storage call
     and changes no condition, order, or exception path. Check this against the
     model actions, not against your intent.
   - **The model no longer describes the code.** A storage call was added, removed,
     reordered, or split; a condition (`IfMatch`, `IfNoneMatch`, lease ID, append
     position) changed; an exception is caught or thrown differently; or a new path
     writes `<exp>.jsonl`, an `-optimizing-*` copy, or a `.compaction/` blob. Edit
     `BlobOptimize.tla` so each changed step again matches one Azure call, with a
     `\*` comment naming the C# call. Write the edit from the code before you rerun,
     not from what makes TLC pass.
   - **The promise changed on purpose.** Change a property only with evidence
     (issue, doc comment, tests), and give the old and new wording in the PR.
3. Run `make formal` and handle any mismatch as below.
4. Run `python3 formal/tla/blob-optimize/fingerprint.py --update`, move the sync
   commit above, and say in the PR description which case applied and why.

If the change adds a covered member, add it to `MODELLED` and to the coverage record.

### A model result does not match `expected.txt`

Print the trace and replay it against the real code one step at a time.

- **A step cannot happen in the code.** The model is wrong. Fix it and say what
  was wrong. Never weaken an invariant or shrink a bound to get a PASS.
- **Every step can happen.** It is a bug in the code. Fix the code. If the fix is
  out of scope, open an issue with the trace in the code's terms and record the
  violated invariant against that issue in `expected.txt`.
- **A bug model now passes.** Your change fixed it. Set its entry to `PASS` with
  the issue number, as models 1-6 do.

### Show that an updated model can still fail

A PASS on an updated model counts only if the update can still fail. Break the
new code in a scratch edit the way a property guards against (drop a lease
condition, skip a verify, reorder two calls), mirror it in the model, confirm
that TLC reports a violation, then revert both. For example, making
`RecoverCompactionsAsync` also skip phase `restored`, and `RecoveryNeeded` exclude
it, makes `4_crash_strands` violate `RecoversWhenQuiescent`.

## Keep in step

`.github/instructions/blob-optimize-tla.instructions.md` tells code review to flag
a fingerprint refresh without a matching model change or explanation. For drift
across many merges, run the pstack `/maintain-formal-verification-skill` with this skill.
