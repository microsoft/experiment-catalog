---
applyTo: "catalog/services/AzureBlobStorageService.cs,catalog/services/AzureBlobStorageMaintenanceService.cs,catalog/services/MaintenanceLock.cs,catalog/controllers/ExperimentsController.cs,formal/tla/blob-optimize/**"
---

# Blob optimize protocol is formally modelled

`formal/tla/blob-optimize/BlobOptimize.tla` is a TLA+ model of experiment blob
optimization racing with result writers. `make formal` checks it in CI.

Code review must flag a pull request that changes any of these without a matching
update to `BlobOptimize.tla`, `expected.txt`, or an explanation in the PR description:

- `AddStorageRecord`, `CopyAsync`, `OptimizeExperimentAsync`, `OptimizeAsync`, or
  the `-optimizing` filter in `GetExperimentsAsync` (`AzureBlobStorageService.cs`)
- `MaintenanceLock` or how `AzureBlobStorageMaintenanceService` acquires it
- The `Optimize` action in `ExperimentsController.cs`
- Any new code path that creates, deletes, or appends to `<experiment>.jsonl` or
  `<experiment>-optimizing.jsonl`

Protocol-relevant changes include the order of blob calls, conditional versus
unconditional creates, leases or ETags, existence checks, locking, and exception
or retry handling.

Also flag:

- `formal/tla/blob-optimize/code.fingerprint` updated while the protocol changed
  but `BlobOptimize.tla` did not. A fingerprint refresh alone means the author
  asserts the model is still accurate; ask them to say why.
- `expected.txt` changed from a violated invariant to `PASS` without a code fix
  for the linked issue (#176 to #181), or from `PASS` to a violation.
- New code that writes the experiment blob outside the paths above, because the
  model will not cover it.
