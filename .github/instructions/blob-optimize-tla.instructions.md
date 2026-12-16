---
applyTo: "catalog/services/AppendBlobCompaction.cs,catalog/services/BlobCompactionOwnership.cs,catalog/services/AzureBlobStorageService.cs,catalog/services/AzureBlobStorageMaintenanceService.cs,catalog/services/MaintenanceLock.cs,catalog/controllers/ExperimentsController.cs,formal/tla/blob-optimize/**"
---

# Blob compaction protocol is formally modelled

`formal/tla/blob-optimize/BlobOptimize.tla` is a TLA+ model of experiment blob
compaction (`AppendBlobCompaction`) racing with result writers, readers, the
recovery scan, and other compactors. `make ci` checks it through `make formal`.
When you change this code, follow the `blob-compaction-tla` skill
(`.agents/skills/blob-compaction-tla/SKILL.md`) to bring the model back in line.

Code review must flag a pull request that changes any of these without a matching
update to `BlobOptimize.tla`, `expected.txt`, or an explanation in the PR description:

- Anything in `AppendBlobCompaction.cs`: phases, the control blob or its ETag,
  source lease fencing (`LeaseIds`), recovery copies, cleanup, or verification
- `BlobCompactionOwnership.cs`: account-wide ownership, renewal, cancellation,
  or disposal; keep renewal and conditional journal writes separate in the model
- In `AzureBlobStorageService.cs`: `AddExperimentAsync`, `SetExperimentDisplayAsync`,
  `SetBaselineForExperiment`, `UpdateExperimentMetadataAsync`, `AddStorageRecord`, `AppendRecordAsync`,
  `LoadExperimentAsync`, `DownloadExperimentAsync`, `GetExperimentContentStreamAsync`,
  `TryGetCachedFileStream`, `DownloadToMemoryAsync`, `DownloadAndCacheBlobAsync`, `OptimizeExperimentAsync`,
  `RecoverCompactionsAsync` (all overloads), `RecoverProjectCompactionsAsync`,
  `OptimizeAsync`, or the `-optimizing` filter in
  `GetExperimentsAsync`
- `MaintenanceLock` or how `AzureBlobStorageMaintenanceService` runs optimize and recovery
- The `Optimize` action in `ExperimentsController.cs`
- Any new code path that creates, deletes, leases, or appends to `<experiment>.jsonl`,
  a `-optimizing-*` copy, or a `.compaction/` control blob

Protocol-relevant changes include the order of blob calls, conditional versus
unconditional creates, leases or ETags, existence and availability checks,
locking, and exception or retry handling.

Also flag:

- `formal/tla/blob-optimize/code.fingerprint` updated while the protocol changed
  but `BlobOptimize.tla` did not. A fingerprint refresh alone means the author
  asserts the model is still accurate; ask them to say why.
- `expected.txt` changed from a violated invariant to `PASS` without a code fix
  for the documented finding, or from `PASS` to a violation.
- New code that writes the experiment blob outside the paths above, because the
  model will not cover it.
