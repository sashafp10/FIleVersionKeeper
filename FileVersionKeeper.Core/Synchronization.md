# Database synchronization

`FolderSyncService.SyncAsync(root, format, cancellationToken, checksumAlgorithms)` scans
the selected root and writes `file-version-keeper.json` there. Compact JSON and SHA-256
are the defaults. The caller can select SHA-256, SHA-512, SHA-1, and/or MD5; unsupported
or empty selections are rejected. Settings persistence and UI integration are separate
tasks. MD5 and SHA-1 are provided for compatibility, not collision resistance.

The result reports added paths, unambiguous checksum-identified moves (including renames),
missing paths, incomplete current/history entries, and merge conflicts. Missing records
and conflicting versions are retained; nested database files are not deleted. A matching
name and size permits recovery of a missing checksum. A unique match at another path is
stored separately as `inferredChecksums`, not as an identity: the entry remains incomplete
until confirmed. Ambiguous matches are left incomplete. New files are hashed against
their own name and size. Duplicate identities are not guessed to be moves.

The scan ignores symbolic links and fails if a database is a link, malformed, or has
unsafe node names. It aborts without writing the root database if a file changes during
hashing. The write uses a same-directory temporary file and rename. Avoid modifying the
tree or running concurrent syncs during a scan; the service is not a filesystem snapshot
or cross-process lock. Nested databases remain in place and may require manual cleanup
after their contents have been reviewed.
