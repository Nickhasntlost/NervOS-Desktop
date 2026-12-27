# Folder Helper

Folder Helper is the first approved agent loop in NervOS Desktop. Its automatic model/tool steps are an exception only for this agent; ordinary tasks and guided workflows keep their existing consent rules. See [decision 0024](decisions/0024-folder-helper.md), [decision 0025](decisions/0025-numes-folder-helper.md) and the [security boundary](security.md#folder-helper).

## Set up Numes (optional)

1. Open **Settings → Cloud connection**.
2. Select **Numes · deepseek/deepseek-v4.1-flash:free**.
3. Enter your Numes API key in the masked **New API key for the selected provider** field. Optionally check **Remember with Windows user protection** to persist it with DPAPI; otherwise it stays in memory for this session only.
4. Select **Test and connect**. NervOS sends only `GET https://api.numes.ai/api/v1/models` with your key to confirm the model is available.

Numes calls use `https://api.numes.ai/api/v1/chat/completions` with `provider.data_collection: "deny"`. Numes itself retains no prompts or responses, but the upstream model provider receives your questions, earlier messages in the chat, and content from any supported file read or searched in the selected folder and its subfolders. Local-only mode blocks Numes completely. Only `deepseek/deepseek-v4.1-flash:free` is counted as `$0` in usage and budget checks; calls and reported tokens are still counted.

## Chat

1. Open **Folder Helper chat →** from **Home**, **Open chat** on the **Folder Helper** card in **My Agents**, or **Open Folder Helper** in **Tools and permissions**.
2. Choose a verified local Ollama model or your connected Numes model, then pick one folder.
3. Type your question (`Enter` to send, `Shift+Enter` for a new line).
4. Approve once for that folder and model. The checkbox explicitly discloses that content from any supported file in this folder and its subfolders, along with earlier messages, may be sent (and to Numes and the model's provider with `data_collection: "deny"` when Numes is selected).
5. Ask follow-up questions in the same chat. Each turn shows your message, collapsible plain-word steps (`Listed files`, `Searched files`, `Read file`, `Trimmed to fit`), the final answer, `Files read`, and (when anything was skipped, scanned, truncated, or unsearched) `Not checked`. Select **Stop** at any time; the rest of the app stays usable while a turn is running.
6. Select **New chat** to clear the in-memory conversation, steps, answers, and approval. Changing the folder or model also starts a new chat so earlier messages never carry over. Turning on local-only mode or disconnecting/replacing Numes revokes Numes chat approval immediately.

## Actions and supported files

- **Actions:** `list_files` (paged, optional `subpath` and `page`), `search_files` (names and extracted contents, optional `subpath` and `page`), `read_file` (large files read in parts via `offset` / `next_offset`), and `finish`.
- **Supported formats (read-only):** `.txt`, `.md`, `.markdown`, `.rst`, `.csv`, `.tsv`, `.log`, `.pdf` (text-based via PdfPig; scanned PDFs with no readable text are reported as not checked), `.docx` (OOXML zip/XML with DTD disabled and size bounds), common config/data files (`.json`, `.jsonc`, `.xml`, `.yaml`, `.yml`, `.toml`, `.ini`, `.cfg`, `.editorconfig`, `.props`, `.targets`, `.csproj`, `.slnx`, `.sln`, `.xaml`, `.sql`, `.graphql`, `.proto`), and common code/script files (`.cs`, `.csx`, `.js`, `.jsx`, `.mjs`, `.cjs`, `.ts`, `.tsx`, `.py`, `.go`, `.rs`, `.java`, `.kt`, `.c`, `.h`, `.cpp`, `.hpp`, `.cc`, `.rb`, `.php`, `.swift`, `.sh`, `.ps1`, `.bat`, `.cmd`, `.html`, `.htm`, `.css`, `.scss`, `.less`, `.vue`, `.svelte`).
- **Always skipped:** `.env`, `.env.*`, `appsettings*.json`, `*.tfvars`, `*.tfvars.json`, keys/certificates (`.pem`, `.key`, `.pfx`, `.p12`, `.crt`, `.cer`, `.der`, `.jks`, `.keystore`, `.kdbx`, `.ppk`, `id_rsa`, `id_ed25519`, `id_ecdsa`, `id_dsa`), credential files (`credentials.json`, `secrets.json`, `*.credentials*`, `client_secret*.json`, `service-account*.json`, `.npmrc`, `.pypirc`, `.netrc`, `.git-credentials`, `.htpasswd`, `*.token`, `*.secret`), `.git` directories, reparse/link targets, hard-link aliases, hidden/system/offline entries, and unreadable subfolders.
- **Secret masking:** Obvious API keys, tokens, private key blocks, and key/password assignments found inside other files are masked before being sent to the model.
- **Coverage rule:** Folder Helper never claims something is absent unless every page and eligible file was checked with zero skipped, scanned, unreadable, or truncated items.

## Limits per turn

| Limit | Ollama | Numes |
|---|---|---|
| Per-request input | 5,000 UTF-8 bytes | 100,000 UTF-8 bytes |
| Per-turn total sent | 40,000 UTF-8 bytes | 400,000 UTF-8 bytes |
| Per-file read chunk | 16 KiB | 64 KiB |
| Total reads per turn | 64 KiB | 256 KiB |
| Time limit per turn | 3 minutes | 5 minutes |
| Max steps per turn | 10 | 10 |
| `list_files` page / scan cap | 40 / 500 | 100 / 5,000 |
| `search_files` hits/page / file cap | 20 / 256 KiB | 50 / 1 MiB |
| PDF max pages / DOCX max text | 50 pages / 512 KiB | 100 pages / 1 MiB |
| Max depth | 8 | 12 |

If a listing, search result, or file chunk exceeds the context budget, Folder Helper shortens it, reports what was left out, and continues instead of stopping the run. Task history keeps only safe task metadata, event stages, and usage aggregates; chat messages, paths, file contents, steps, and answers stay in memory only.
