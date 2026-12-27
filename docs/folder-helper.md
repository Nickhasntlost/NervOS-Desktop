# Folder Helper

Folder Helper is the first approved agent loop in NervOS Desktop. Its automatic model/tool steps are an exception only for this agent; ordinary tasks and guided workflows keep their existing consent rules. See [decision 0024](decisions/0024-folder-helper.md), [decision 0025](decisions/0025-numes-folder-helper.md) and the [security boundary](security.md#folder-helper).

## Set up Numes (optional)

1. Open **Settings → Cloud connection**.
2. Select **Numes · deepseek/deepseek-v4.1-flash:free**.
3. Enter your Numes API key in the masked **New API key for the selected provider** field. Optionally check **Remember with Windows user protection** to persist it with DPAPI; otherwise it stays in memory for this session only.
4. Select **Test and connect**. NervOS sends only `GET https://api.numes.ai/api/v1/models` with your key to confirm the model is available.

Numes calls use `https://api.numes.ai/api/v1/chat/completions` with `provider.data_collection: "deny"`. Numes itself retains no prompts or responses, but the upstream model provider receives your questions, earlier messages in the chat, and the contents of the files read. Local-only mode blocks Numes completely. Only `deepseek/deepseek-v4.1-flash:free` is counted as `$0` in usage and budget checks; calls and reported tokens are still counted.

## Chat

1. Open **Folder Helper chat →** from **Home**, **Open chat** on the **Folder Helper** card in **My Agents**, or **Open Folder Helper** in **Tools and permissions**.
2. Choose a verified local Ollama model or your connected Numes model, then pick one folder.
3. Type your question (`Enter` to send, `Shift+Enter` for a new line).
4. Approve once for that folder and model. The checkbox explicitly discloses that earlier messages and the files read are sent again with follow-up questions (and to Numes and the model's provider with `data_collection: "deny"` when Numes is selected).
5. Ask follow-up questions in the same chat. Each turn shows your message, the live step list (`list_files`, `read_file`, `Context notice`, `Finish`), and the final answer listing the files read. Select **Cancel run** at any time; the rest of the app stays usable while a turn is running.
6. Select **New chat** to clear the in-memory conversation, steps, answers, and approval. Changing the folder or model also starts a new chat so earlier messages never carry over. Turning on local-only mode or disconnecting/replacing Numes revokes Numes chat approval immediately.

## Access and limits

- The selected folder is the only filesystem scope. The app reads only UTF-8 `.txt` and `.md` files under it. Path traversal, links/reparse points and hard-link aliases are refused. Unreadable subfolders are skipped and reported. The app never writes or executes commands.
- Questions, earlier conversation messages, and file contents are treated as untrusted data. Model replies must match the strict action schema (optionally wrapped in a single ` ``` ` or ` ```json ` fence); any unsupported or malformed action stops with an explanation.
- One Folder Helper turn may be queued or active at a time. The same limits apply to both Ollama and Numes per turn: 10 model calls, 3 minutes, 16 KiB per file, 64 KiB total reads, 100 listed files from a bounded scan, 5,000 UTF-8 bytes per request, 40,000 UTF-8 bytes per turn, and up to 4,000 characters for the `finish` answer.
- Follow-up questions include as many recent completed exchanges as fit within the per-request byte budget; older exchanges are dropped first and a visible `Context notice` step is shown.
- Rate limits (`429`) and `data_collection: "deny"` rejections stop immediately with a clear message and never retry or fall back to another model/provider.
- Task history keeps only safe task metadata, event stages and usage aggregates. The chat transcript, selected path, file contents, intermediate details and final answers are memory-only.

The fake-model and fake-server tests exercise the loop, multi-turn chat, and Numes wire contract without Ollama or a live Numes key. For the automated and remaining manual checks, see [testing](testing.md#folder-helper).
