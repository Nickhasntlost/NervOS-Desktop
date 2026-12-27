# 0025 · Numes cloud option for Folder Helper

**Status:** Approved for implementation

## Context

Decision 0024 added Folder Helper as the sole automatic read-only loop, initially limited to local Ollama. The user requested adding Numes (`https://api.numes.ai/api/v1`) with `deepseek/deepseek-v4.1-flash:free` as an optional cloud model for Folder Helper while keeping Ollama, existing read-only protections, size limits, and local-only blocking.

## Decision

Allow Folder Helper to use either a verified local Ollama model or the single active Numes cloud connection (`Provider.Numes`, model `deepseek/deepseek-v4.1-flash:free`). OpenAI and Gemini remain excluded from Folder Helper.

- Reuse **Settings → Cloud connection** and `WindowsCredentials` (DPAPI when Remember is checked, session-only otherwise). Connection test sends only `GET https://api.numes.ai/api/v1/models` with the Bearer key.
- Chat completions call `POST https://api.numes.ai/api/v1/chat/completions` with `stream: false`, `max_tokens: 4096`, and `provider: { data_collection: "deny" }`. No redirects, cookies, retries, fallback, or relaxing `data_collection: "deny"`.
- If Numes rejects `data_collection: "deny"` (or returns `429` rate limit), stop with a clear message and do not retry. Never log or expose raw error payloads or keys.
- Require explicit run approval disclosing that the goal and contents of the files read will be sent to Numes and the upstream model provider. Reset consent when switching models.
- Block Numes in local-only mode and revoke active Numes runs if local-only is enabled or the connection changes/disconnects. Recheck authority and key on every model turn.
- Keep all read-only rules, `.txt`/`.md` restrictions, path/link checks, 10-step/3-minute/size/context limits, single-run slot, memory-only content, and Cancel identical to Ollama.
- Treat `deepseek/deepseek-v4.1-flash:free` (and only this model) as `$0` in usage and budget checks (no `UnknownCost`, no budget block), while still counting calls and reported tokens and enforcing daily call limits.
- Accept a valid action JSON object wrapped in a single markdown code fence (` ``` ` or ` ```json `) while keeping all other schema parsing strict.

## Affected checks

See [Folder Helper verification](../testing.md#folder-helper), [provider boundary](../providers.md), and [trust boundaries](../security.md).

## Supersedes

Extends [0024](0024-folder-helper.md) to add Numes as an explicitly approved cloud option alongside local Ollama; does not generalize automatic loops to other agents or workflows.
