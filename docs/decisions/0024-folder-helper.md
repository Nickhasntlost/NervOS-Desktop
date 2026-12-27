# 0024 · Folder Helper

**Status:** Approved for implementation

## Context

The desktop's ordinary task contract admits one reviewed immutable input and at most one model submission. Existing local tools require a separate single-use approval, while guided runs require approval for each model step. The first real file-oriented agent needs a bounded local loop, but must not broaden automatic authority for other agents or persist private folder content.

## Decision

Add Folder Helper as the sole exception. A user chooses one local folder, supplies a goal, selects a verified Ollama model and explicitly approves one run. The run is one item in the existing TaskManager FIFO and task history. The loop allows at most ten local model calls and only the registered `list_files`, `read_file` and `finish` actions. The first two actions remain subject to the Folder Helper tool identity's current permissions. All model turns share existing dispatch authority, daily call-limit and usage accounting. The user can cancel through the normal queued-task cancellation path. One Folder Helper run may be active/queued at a time.

No cloud model, fallback, retry, write action, shell command, other tool, new worker or parallel execution is added. The selected model and folder remain pinned to the approved run. File content is untrusted data and cannot change the action registry or folder boundary. Files are limited to UTF-8 `.txt` and `.md` within one selected local fixed-drive folder. Traversal, links/reparse points and hard-link aliases are rejected. Input context, reads, listing size, step count and elapsed time are bounded; any truncation/skips are made visible. Ollama's own model context validation remains authoritative.

The goal, selected root, file contents, model prompts/replies, step details and final answer stay in memory and are never saved in task history or Results. Persist only ordinary safe task metadata, state events and aggregate usage. Each model call increments the existing shared call counters and records available token usage.

## Alternatives considered

- A general autonomous agent/tool framework: rejected because it would grant unrelated agents new authority and enlarge the trusted surface.
- Separate history rows for each internal model call: rejected because the run is one user-approved task and the existing queue/history already represents its lifecycle.
- Persisting intermediate or final output as a Result: rejected because Folder Helper is explicitly session-only and its file-derived output may contain private content.
- Cloud fallback or retry after local uncertainty: rejected to preserve local-only behavior and avoid duplicate or unexpected submissions.

## Consequences

- The ordinary one-submission rule remains unchanged; only Folder Helper uses this bounded loop.
- Task history can show safe status and usage after restart, but cannot restore its goal or details.
- The UI must show each step and any omitted content from memory, and provide cancellation.
- Tests must use a fake local model and isolated temporary folder; no live Ollama installation is required.

## Affected checks

See [Folder Helper verification](../testing.md#folder-helper) and [trust boundaries](../security.md#folder-helper).

## Supersedes

No prior decision is generally superseded. This decision narrows the one-submission/explicit-step principles to add one explicitly named, user-approved exception only.
