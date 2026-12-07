# Video workflow

Select a root, then a video or a folder inside it (an empty input processes the whole
root recursively). Sync scans the root and reports missing, incomplete, and conflicting
entries. Do not run sync and processing concurrently in another app instance or modify
the tree during a run: the core services do not provide cross-process locking.

Choose HandBrakeCLI or FFmpeg, codec, container, quality and optional Intel QSV encoding.
QSV requires supported hardware and a compatible executable. FFmpeg and FFprobe are
also required for verification and probing. For changed resolutions, all discovered videos are probed
before processing; the preview shows each change and requires explicit batch consent if
any upscale. If any preview fails, the whole batch is stopped before processing; correct
the problem or select a smaller scope. The processor independently enforces the upscale
gate. Avoid changing the input tree between preview and processing.

Choose algorithmic verification or a locally running Ollama vision model. Verification
and the required reduction always gate deletion; the delete checkbox is cleared each
time processing starts and is not saved. Cancellation preserves completed outcomes;
partial/rejected outputs can remain and must be reviewed before retrying.

Use **Save settings** to persist editable options in the user's application-data
directory as `FileVersionKeeper/ui-settings.json`. A settings load failure is shown and
does not automatically overwrite the file. The delete checkbox is deliberately excluded.
