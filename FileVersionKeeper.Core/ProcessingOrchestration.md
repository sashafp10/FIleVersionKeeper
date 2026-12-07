# Processing orchestration

`ProcessingOrchestrator` accepts a processor, verifier and optional database storage.
`ProcessAsync` accepts a root and either one video or a directory below it; directory
inputs discover supported video extensions recursively. Progress and the returned list
contain one outcome per file (and discovery errors). Cancellation propagates.

Outputs are siblings named `<stem>.processed.mkv` or `<stem>.processed.mp4`; existing
files and existing database entries are never overwritten. Failed or rejected outputs
are retained for inspection and must be removed or moved before retrying. Checksums
default to SHA-256 and can use the synchronization service's supported algorithms.
Run `FolderSyncService.SyncAsync` first when nested databases need merging or when
external folder changes need reconciliation; orchestration updates the root database
but does not perform that separate full-root synchronization.

A successful retained output is recorded separately from its original. With auto-delete,
the original is staged only after processing, verification, size and checksum checks pass;
the root database is atomically updated with the previous version and its removal/location
metadata before the staged original is deleted. Save or deletion errors attempt to restore
both the original and the previous database, with rollback errors reported in the outcome.
Injected storage must provide atomic saves that leave the prior database intact on failure.

Do not run concurrent sync/processing operations or modify the files during a run:
there is no cross-process lock. A process or machine crash during the short staging
transaction may leave a `.fvk-*.pending` file or require database reconciliation;
preserve that file and run sync/recovery before retrying. Checksums reduce accidental
changes but do not protect against a hostile concurrent filesystem actor.
