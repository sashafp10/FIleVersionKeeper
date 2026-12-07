# FileVersionKeeper - Phase 1 Implementation

## Decisions

- Cross-platform desktop: C# on .NET 9 with Avalonia.
- Targets: Windows and Linux.
- Video engines: HandBrakeCLI is the default; FFmpeg is supported as an alternative.
- Verification is mandatory before an original can be deleted.
- Verification options:
  - Algorithmic frame comparison using FFmpeg.
  - Ollama local vision-model adapter.
- Verification and deletion are independent safety gates. Automatic deletion is enabled only by an explicit UI checkbox and only after a successful size reduction and verification pass.
- 2K/4K resolution targets notify the user before processing; available FFmpeg/HandBrake scaling strategies are presented, and the app never upscales unless the user explicitly confirms.
- Database format: compact JSON by default, with a setting for formatted JSON. Both formats are read automatically.
- Unit tests follow Arrange-Act-Assert.

## Project Structure

- `FileVersionKeeper.Core`: domain models, JSON database, checksums, size policy, processor and verifier abstractions.
- `FileVersionKeeper.UI`: Avalonia desktop application.
- `FileVersionKeeper.Tests`: unit tests for core behavior.

## Database

The database is stored at the root as `file-version-keeper.json`. It contains the complete folder tree:

- A folder has `type`, `name`, and `files`.
- A file entry has name, size, creation/removal dates, checksums, optional location history, and version history.
- A file is unique by size plus at least one configured checksum.
- Existing compact and formatted JSON documents are accepted.

If several databases are discovered below the root, their data is merged into the database at the top-level root. Merge conflicts are resolved by checksum identity and filename path.

## Processing Pipeline

1. Discover the selected file or subfolder.
2. Create or refresh database entries and checksums.
3. Build processor arguments from UI settings.
4. Process the file with HandBrakeCLI or FFmpeg.
5. Verify output existence, size, and media integrity.
6. Run the selected verification provider.
7. Apply the size reduction policy.
8. If all gates pass and auto-delete is enabled, replace the original with a recorded location/history entry.

Any processing or verification failure remains recoverable and is logged. The original is never deleted automatically on failure.

## Verification

All verifiers must return a pass/fail result with evidence and diagnostics. The algorithmic verifier is preferred when FFmpeg is available because it does not require a model. The Ollama verifier sends sampled frames to a configured local `/api/generate` endpoint and expects a machine-readable JSON verdict.

## Logging

Each run creates a separate timestamped log file and also writes clear console logs. Logs include selected paths, processor command without secrets, verification evidence, size policy results, and deletion decisions.

## Remaining Phase 1 Work

- Add a real file/folder picker dialog.
- Add processor executable discovery and settings persistence.
- Add FFprobe duration/resolution discovery.
- Add adaptive frame extraction and Ollama vision prompts.
- Publish Windows and Linux build artifacts.
