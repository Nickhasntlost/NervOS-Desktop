# Folder Helper

Folder Helper is the first approved local agent loop in NervOS Desktop. Its automatic model/tool steps are an exception only for this agent; ordinary tasks and guided workflows keep their existing consent rules. See [decision 0024](decisions/0024-folder-helper.md) and the [security boundary](security.md#folder-helper).

## Run

1. Open **Tools and permissions**, then **Open Folder Helper**.
2. Check installed Ollama models. Select one verified local model, choose one folder, and enter a goal.
3. Review the read-only permission state and select **I approve this local Folder Helper run**.
4. Start the run. The local model may choose `list_files`, `read_file` or `finish`. Follow each visible step in the session UI. Select **Cancel run** at any time.
5. The final answer and step details remain visible only until cleared or NervOS exits. They are not saved as Results.

## Access and limits

- The selected folder is the only filesystem scope. The app reads only UTF-8 `.txt` and `.md` files under it. Path traversal, links/reparse points and hard-link aliases are refused. The app never writes, executes commands or calls cloud models.
- The goal and file contents are treated as untrusted data. Model replies must match the strict action schema; any unsupported or malformed action stops with an explanation.
- One Folder Helper run may be queued or active at a time. A run stops after 10 model calls or 3 minutes. It reads at most 16 KiB per file and 64 KiB total, lists at most 100 files from a bounded scan, caps each request at 5,000 UTF-8 bytes and the whole run at 40,000 UTF-8 bytes. The Ollama adapter also checks the selected model's context.
- If content is truncated or skipped to meet bounds, the UI reports that. Each model call uses the shared daily call allowance and contributes to aggregate usage when Ollama reports token counts.
- Task history keeps only safe task metadata, event stages and usage aggregates. The goal, selected path, file contents, intermediate details and final answer are memory-only. No retry is attempted.

The fake-model integration tests exercise the loop without Ollama. For the automated and remaining manual checks, see [testing](testing.md#folder-helper).
