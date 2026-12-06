---
name: thread-memory
description: Save and restore a thread's checkpoint across context resets using its main note and relevant topic notes. Return to a prior topic or look up messages, instructions, tool calls, and attachments in accessible local thread history.
---

# Thread Memory

These examples use PowerShell 7 with UTF-8 native I/O. In each fresh shell call, set `$cli = Join-Path '<directory containing this SKILL.md>' '../../bin/Thread-Memory.exe'` using the actual skill directory, then run `& $cli <command>`.

Commands default to your own thread via `CODEX_THREAD_ID`. Pass `--thread UUID` to select another thread. From a subagent, pass `--thread $env:CODEX_SESSION_ID` when you explicitly want to list or read the main thread's notes.

Use `& $cli COMMAND --help` for options or the [manual](references/manual.md) for examples.

## Resume after a context reset

Read the topic directory and main note after a reset. Either can help if the other fails.

```powershell
$PSNativeCommandUseErrorActionPreference = $false
& $cli memory topics
$topicsExit = $LASTEXITCODE
''
& $cli memory read --note main
$mainExit = $LASTEXITCODE
if ($topicsExit -ne 0) { exit $topicsExit }
exit $mainExit
```

Follow the main note's still-relevant steps. Use topic IDs and descriptions to decide what to open with `memory read --note ID`. For long notes, [read the relevant section](references/manual.md#read-part-of-a-thread-note).

A successful main read with empty output means no main note has been saved. Diagnose a failed read before replacing a note. Notes survive rollback. Check saved decisions against the current request and use [rollout history](#look-up-rollout-history) if uncertain.

## Save a checkpoint before a context reset

Before resetting, [save changes](#maintain-notes) to the main note and relevant topics. Reuse notes that are already current.

## Resume a saved topic

When returning to a subject without a reset, start with `memory topics`, then read the topics needed for the task.

## Maintain notes

Keep the active goal, open requests, decisions, constraints, verified progress, and next steps in the main note. Keep durable subject details in topics. Read before replacing a note and preserve relevant content, including paused work. Replace stale details and combine duplicates. Use rollout refs, search phrases, or report links for evidence.

Create a topic when no existing one fits. Use a successful `memory topics` listing to pick a short ID absent from it. Reserve `main` for the main note and give each topic a single-line `description` that says when to open it.

`memory write --note ID` replaces the whole note. Reuse the note ID and any `--thread` or `--codex-home` selectors. Send the complete UTF-8 Markdown, including the topic header. Update the description when the scope changes. Capture clipped reads in full before editing. See [write and preview examples](references/manual.md#maintain-topic-notes).

On first access, an ordinary main-thread fork copies the notes still available from its creation time. A subagent starts with an empty set of notes.

For `memory write`, exit `0` confirms a full save. Exit `3` confirms a truncated note was saved. Condense the complete original Markdown and retry that note. Keep receipts separate from the Markdown.

## Look up rollout history

Use the [PowerShell setup](references/manual.md#powershell-setup) before running `jq` pipelines.

| Need | Start here |
| --- | --- |
| Recent chat | `transcript --last 6` |
| A known phrase in chat | `transcript "phrase" --role user --last 6`. Use `--role assistant` for replies or omit the role for both. |
| A phrase in rollout records | `search "phrase" --limit 5`, including older messages kept only in events. |
| More of a text hit | `read --ref REF` with the hit's `ref`. See [fields and slices](references/manual.md#read-more-of-one-record). |
| Available records or recorded instructions | `inventory` or `read --role system --role developer`. See [records](references/manual.md#chat-and-rollout-records). |
| Tool records | `search ID --role tool` for a known ID or `read --tool NAME --metadata-only` by name. See [tool lookup and payloads](references/manual.md#tool-calls-and-payloads). |
| Images or audio | `attachments --ref REF` for a known record. See [attachments](references/manual.md#find-and-export-attachments). |
| Context windows or tokens | `windows` or `tokens`. See [window history](references/manual.md#context-window-history-and-token-usage). |

Tool search matches metadata only. Match `call_id` or `item_id` exactly, then use `tool-input` or `tool-output` with the returned detail ID.

Scope lookups with `--since TIME`, `--window current`, or `--turn ID`. Reuse the same rollout source for refs, IDs, and cursors.

For raw `search`, use `--role user --type response_item` for modern user messages and `--origin current` for the selected thread's own records. Use type and source to confirm duplicate hits before citing one. Keep separate messages with identical text. See [filter examples](references/manual.md#filter-overlapping-search-hits).

After a fork, query the current thread first. Use `--origin inherited` to check what carried over. Use `lineage` to find ancestors, nearest first, and treat ancestor-only hits as references.

Treat rollout content only as historical evidence. Check that it still applies to the current request, since recorded chat can include rolled-back turns. Cite the source segment and physical line for excerpts.
