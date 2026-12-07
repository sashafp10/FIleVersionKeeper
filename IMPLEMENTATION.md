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

Each run creates a unique timestamped log in the application-data directory under
`FileVersionKeeper/logs` and writes the same lines to the console. On Windows the app
also opens a console when launched outside a terminal. Logs record processor exit status,
verification and size-gate outcomes, deletion decisions, sync counts and error types.
They deliberately omit paths, commands, tool output, verifier evidence, endpoints and
exception messages to avoid recording secrets or file contents. The UI displays per-file
details; keep it open when investigating a failure.

## Settings

Use **Save settings** to write `FileVersionKeeper/ui-settings.json` in the user's
application-data directory (`%APPDATA%` on Windows, normally `~/.config` on Linux).
The UI's existing settings include tool paths, verifier, Ollama model and endpoint,
checksums, JSON format and reduction threshold. Defaults use HandBrakeCLI, algorithmic
verification, SHA-256, 10% reduction and compact database JSON. Auto-delete is never
saved and must be explicitly enabled each run. Missing settings use defaults; invalid,
unreadable or unrecognized settings produce an error and are not overwritten on load.
Save explicitly only after resolving a settings error. The settings file is not a secret
store; do not put credentials in it. Ollama endpoints must be local loopback URLs.

## Build and run

Install the .NET 9 SDK and run from the repository root:

```sh
dotnet build FileVersionKeeper.sln
dotnet test FileVersionKeeper.sln
dotnet run --project FileVersionKeeper.UI/FileVersionKeeper.UI.csproj
```

On Debian/Ubuntu, install the video tools with `sudo apt install handbrake-cli ffmpeg`.
On Windows, install HandBrakeCLI from the official HandBrake downloads and an FFmpeg
build containing both `ffmpeg.exe` and `ffprobe.exe`; add their directories to `PATH`
or enter their full executable paths in the UI. On Linux, similarly use `PATH` or set
the executable paths in the UI. FFmpeg and FFprobe are needed for probing and both
verification modes even when HandBrakeCLI is the processor. A graphical desktop is
required. If using Ollama, install and start Ollama locally and pull a vision-capable
model (for example `ollama pull llava`); select Ollama and configure the local endpoint
and model in the UI.

Choose a root and a file or subfolder, configure the processor and verification, then
process or synchronize. Verification and size reduction always gate deletion; failed
or rejected output may remain on disk for review. Avoid changing the tree during a run
or running multiple instances on the same root.

## Remaining Phase 1 Work

- Publish Windows and Linux build artifacts and verify on both platforms.

## Integration validation (Task 7)

- On Linux, a clean restore and solution build/test passed with .NET SDK 9.0.124;
  the application opened a visible window on an existing desktop display.
- The integration tests exercise the UI workflow, real processor, probe, verifier,
  checksum and database wiring with fake tools, including failed verification,
  insufficient reduction, disabled auto-delete and successful replacement. A Unix
  smoke test also launches fake executable tools through the production process
  runners; it requires `/bin/sh`, `head` and `/dev/zero` and is not run on Windows.
- Windows startup and HandBrakeCLI were unavailable in this environment. Installed
  FFmpeg/FFprobe and Ollama were identified, but no vision-capable Ollama model was
  installed; real media processing, hardware encoding and Ollama verification were
  not validated in this pass.
- The .NET 9.0.124 compiler emitted CS9057 warnings because the Avalonia 12.2.1
  analyzers reference a newer compiler; the build and tests still passed.
