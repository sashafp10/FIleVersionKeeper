# FileVersionKeeper Phase 1 - Model Handoff Tasks

Give each task card to a separate model. Keep the shared instructions with every prompt.
Do not assign tasks with overlapping file ownership to models at the same time.

## Shared instructions for every model

Work only on the task described below. Read `idea.md` and `IMPLEMENTATION.md` first.
Preserve the current .NET 9, C#, Avalonia, and xUnit setup. Follow Arrange-Act-Assert
in tests. Do not add audio or image processing, external cloud AI, or unrelated features.
Never delete or overwrite an original file unless the processing pipeline has explicitly
enabled deletion and both its verification and size-reduction gates have passed. Report
files changed, design decisions, commands run, and any remaining limitations.

## Task 1 - Typed JSON database and folder synchronization

**Prompt**

Implement reliable typed models and persistence for the root-folder JSON database described
in `idea.md`. Support nested folders, current file metadata, version history, location
metadata, and checksums. Read both compact and indented JSON; write in the configured
format. Add a sync service that scans a selected root, updates relative paths/names and
metadata, and merges any nested database files into the root database without losing
history. Treat missing checksums as incomplete entries and report them; calculate checksums
only when the matching-name-and-size rule from the spec is satisfied. Keep paths rooted
under the selected root and test merge conflicts and malformed input.

**Own these files**

- `FileVersionKeeper.Core/Models.cs`
- `FileVersionKeeper.Core/JsonDatabase.cs`
- New persistence/synchronization files under `FileVersionKeeper.Core/`
- New focused tests under `FileVersionKeeper.Tests/`

**Acceptance checks**

- Round-trip tests cover nested folders and history in both JSON formats.
- Sync tests cover added, moved, renamed, and removed files, plus nested database merge.
- Entries with no checksums are reported as incomplete, not treated as verified identities.
- `dotnet test FileVersionKeeper.Tests/FileVersionKeeper.Tests.csproj` passes.

## Task 2 - Video processor adapters and media probing

**Prompt**

Implement robust HandBrakeCLI and FFmpeg adapters in the existing processor abstraction.
Use safe argument-list APIs (never shell-concatenate user paths), validate executables and
outputs, surface exit code/stdout/stderr, and support cancellation. Ensure configured
container, codec, quality, resolution, and hardware options map to valid tool arguments.
Add FFprobe-based duration and dimensions probing. For 2K/4K targets, report whether the
target is an upscale or downscale and require explicit opt-in before upscaling. Do not
silently claim unsupported options are active. Add unit tests around argument construction,
validation, cancellation, and resolution classification; do not require installed media
tools in unit tests.

**Own these files**

- `FileVersionKeeper.Core/Processing.cs`
- New media-probing files under `FileVersionKeeper.Core/`
- New focused tests under `FileVersionKeeper.Tests/`

**Acceptance checks**

- Paths containing spaces and shell-special characters are passed as single arguments.
- Each processor has its own correct argument mapping and defaults.
- 2K/4K upscaling is blocked until explicitly confirmed.
- Processor failures and cancellation are surfaced without success-shaped fallbacks.

## Task 3 - Video verification providers

**Prompt**

Complete `IVideoVerifier` implementations. The algorithmic provider must use FFmpeg/FFprobe
to sample frames near the beginning, middle, and end, retry nearby timestamps when a frame
is missing or poorly aligned, normalize frame dimensions, compare with a documented
perceptual metric/threshold, and return evidence for each sample. Do not equate streams by
comparing only aggregate whole-video SSIM. The local Ollama provider must extract and send
actual sampled frames to a configured local vision model, request a strict JSON verdict,
validate the response, and treat missing frames, malformed responses, HTTP errors, and
timeouts as verification failure. Keep the interface stable unless a change is necessary;
make thresholds and sampling settings testable. Add tests with fake process/HTTP handlers
so unit tests do not require FFmpeg or Ollama to be installed.

**Own these files**

- `FileVersionKeeper.Core/Verification.cs`
- New verifier/helper files under `FileVersionKeeper.Core/`
- New focused tests under `FileVersionKeeper.Tests/`

**Acceptance checks**

- Both providers compare visual samples from both source and output.
- Adaptive nearby-frame retries and comparison evidence are covered by tests.
- Ollama failures and invalid output fail closed.
- The provider can be cancelled and does not leave child processes running.

## Task 4 - Safe processing orchestration and version history

**Prompt**

Create a core processing service that coordinates discovery, checksum metadata, selected
video processor, verification, size-reduction policy, and database update. Support one file
and recursive batch input within a chosen root, including processing a subfolder while
persisting to the root database. Enforce ordering: never delete the original before output
is complete, verified, meets the configured size-reduction threshold, and the explicit
auto-delete option is on. On successful replacement, record removal date, location/storage
information, and the previous version in history. On any failure, preserve the original,
report a clear per-file result, and leave the database consistent. Add tests using fakes for
processor, verifier, and storage.

**Dependencies**

- Tasks 1, 2, and 3 must define their public contracts first.

**Own these files**

- New orchestration files under `FileVersionKeeper.Core/`
- `FileVersionKeeper.Core/Policies.cs` only if required; coordinate any contract change
- New orchestration tests under `FileVersionKeeper.Tests/`

**Acceptance checks**

- Tests prove that failed processing, failed verification, insufficient reduction, and
  disabled auto-delete never delete the original.
- Successful runs persist version history and produce per-file outcomes.
- Batch errors do not prevent unrelated files from being processed.

## Task 5 - Avalonia UI integration

**Prompt**

Finish the Avalonia UI for the agreed first-phase workflow. Add real root-folder and
single-file/folder pickers, root-contained subfolder selection, processor-specific video
options, resolution/upscale warning and confirmation, algorithmic/Ollama verification
selection and configuration, required reduction percentage, and explicit auto-delete
checkbox. Connect the UI to the core orchestration service; support batch progress,
per-file results, cancellation, and sync. Make settings editable and persisted. Keep audio
and image tabs out of scope. Ensure UI labels make clear that verification is mandatory
before deletion. Do not implement processing logic in event handlers.

**Dependencies**

- Task 4 core orchestration API should be agreed before UI wiring begins.
- Tasks 2 and 3 provide processor and verifier choices.

**Own these files**

- `FileVersionKeeper.UI/MainWindow.axaml`
- `FileVersionKeeper.UI/MainWindow.axaml.cs`
- New UI view-model/dialog/settings files under `FileVersionKeeper.UI/`

**Acceptance checks**

- Users can select either a file or batch folder under a selected root.
- The UI displays upscale warnings before starting work.
- Progress, cancellation, and per-file failures are visible.
- No UI flow can bypass the core deletion safety gates.

## Task 6 - Session logging, settings, and build/run documentation

**Prompt**

Complete app settings and session logging for the first phase. Create a separate log per
run, write useful diagnostics to console and file, include processor/verifier outcomes and
deletion decisions, and avoid logging secrets or unnecessary file contents. Persist user
settings such as processor executable paths, selected verifier, Ollama endpoint/model,
checksum algorithms, JSON formatting, and reduction threshold. Document installing
HandBrakeCLI/FFmpeg and running the app on Windows and Linux. Add focused tests for settings
defaults, load/save, and log file creation.

**Own these files**

- `FileVersionKeeper.Core/Logging.cs`
- New configuration/settings files under `FileVersionKeeper.Core/` or a dedicated project
- `IMPLEMENTATION.md` and focused tests
- Avoid editing UI event handlers owned by Task 5; coordinate settings API first.

**Acceptance checks**

- Defaults are safe and usable; compact JSON remains the default.
- Each session gets a unique log file, with matching console messages.
- Settings errors are surfaced and do not silently reset user preferences.

## Task 7 - Integration and release verification

**Prompt**

After Tasks 1-6 are merged, perform a phase-one integration pass. Fix only integration
issues within the defined scope. Verify clean restore/build/test and confirm the app starts
on Windows and Linux (or document any unavailable platform validation). Add a small number
of integration tests for the real core wiring using temporary files and fake external
tools. Check the README/implementation instructions for accurate setup and safety behavior.
Do not expand scope.

**Dependencies**

- Tasks 1-6.

**Acceptance checks**

- `dotnet build FileVersionKeeper.sln` and `dotnet test FileVersionKeeper.sln` pass.
- No path permits deletion when verification or size criteria fail.
- Document any platform/tool dependency that could not be validated.

## Suggested delegation order

- Parallel: Tasks 1, 2, 3, and 6 (agree on interfaces; keep file ownership separate).
- Then: Task 4 after the contracts are stable.
- Then: Task 5 after the orchestration API is agreed.
- Last: Task 7 after integration.

## Current gaps to keep in mind

- `FfmpegFrameVerifier` currently computes one whole-stream SSIM score; it does not yet
  perform adaptive timestamp sampling.
- `OllamaVideoVerifier` currently sends a text-only request, not video frame images.
- The UI currently has no real picker or orchestration wiring.
- Current processor UI behavior is not a complete safe batch pipeline; do not treat it as
  production-ready.
