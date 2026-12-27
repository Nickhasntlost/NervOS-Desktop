# Folder Helper

Folder Helper is the first approved agent loop in NervOS Desktop. Its automatic model/tool steps are an exception only for this agent; ordinary tasks and guided workflows keep their existing consent rules. See [decision 0024](decisions/0024-folder-helper.md), [decision 0025](decisions/0025-numes-folder-helper.md) and the [security boundary](security.md#folder-helper).

## Set up Numes (optional)

1. Open **Settings → Cloud connection**.
2. Select **Numes · deepseek/deepseek-v4.1-flash:free**.
3. Enter your Numes API key in the masked **New API key for the selected provider** field. Optionally check **Remember with Windows user protection** to persist it with DPAPI; otherwise it stays in memory for this session only.
4. Select **Test and connect**. NervOS sends only `GET https://api.numes.ai/api/v1/models` with your key to confirm the model is available.

Numes calls use `https://api.numes.ai/api/v1/chat/completions` with `provider.data_collection: "deny"`. Numes itself retains no prompts or responses, but the upstream model provider receives your goal and the contents of the files read. Local-only mode blocks Numes completely. Only `deepseek/deepseek-v4.1-flash:free` is counted as `$0` in usage and budget checks; calls and reported tokens are still counted.

## Run

1. Open **Tools and permissions**, then **Open Folder Helper** (or click **Folder Helper →** on Home).
2. Choose a verified local Ollama model or your connected Numes model. Pick one folder and enter a goal (up to 2,000 characters and 2,000 UTF-8 bytes).
3. Review the read-only permission state and the approval checkbox (for Numes, it explicitly states that your goal and the files read are sent to Numes and the model's provider with `data_collection: "deny"`).
4. Start the run. The model may choose `list_files`, `read_file` or `finish` (plain JSON or one single JSON code fence). Follow each visible step in the session UI. Select **Cancel run** at any time; the rest of the app stays usable while the run is active.
5. The final answer lists the files read and stays in memory only until cleared or NervOS exits. Nothing is saved to Results.

## Access and limits

- The selected folder is the only filesystem scope. The app reads only UTF-8 `.txt` and `.md` files under it. Path traversal, links/reparse points and hard-link aliases are refused. Unreadable subfolders are skipped and reported. The app never writes or executes commands.
- The goal and file contents are treated as untrusted data. Model replies must match the strict action schema (optionally wrapped in a single ` ``` ` or ` ```json ` fence); any unsupported or malformed action stops with an explanation.
- One Folder Helper run may be queued or active at a time. The same limits apply to both Ollama and Numes: 10 model calls, 3 minutes, 16 KiB per file, 64 KiB total reads, 100 listed files from a bounded scan, 5,000 UTF-8 bytes per request, 40,000 UTF-8 bytes per run, and up to 4,000 characters for the `finish` answer.
- Rate limits (`429`) and `data_collection: "deny"` rejections stop immediately with a clear message and never retry or fall back to another model/provider.
- Task history keeps only safe task metadata, event stages and usage aggregates. The goal, selected path, file contents, intermediate details and final answer are memory-only.

The fake-model and fake-server tests exercise the loop and Numes wire contract without Ollama or a live Numes key. For the automated and remaining manual checks, see [testing](testing.md#folder-helper).
