---
name: thread-memory
description: Save and restore a thread's checkpoint across context resets using its main note and relevant topic notes. Return to a prior topic or look up messages, instructions, tool calls, and attachments in accessible local thread history.
---

# Thread Memory

These examples use PowerShell 7 with UTF-8 native I/O. In each fresh shell call, set `$cli = Join-Path '<directory containing this SKILL.md>' '../../bin/Thread-Memory.exe'` using the actual skill directory, then run `& $cli <command>`.

Commands default to your own thread via `CODEX_THREAD_ID`. Pass `--thread UUID` to select another thread. From a subagent, pass `--thread $env:CODEX_SESSION_ID` when you explicitly want to list or read the main thread's notes.

Use `& $cli --help` for quick examples and `& $cli COMMAND --help` for options. For worked examples, follow the relevant link below or start with the [manual's table of contents](references/manual.md).

## Resume after a context reset

After a context reset, start with the topic directory and main note. Either read can still be useful if the other fails.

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

Use the current request to identify relevant topics by ID and description. Follow the main note's next steps that still apply to the current request, using `memory read --note ID` when you reach a step that calls for a topic note or when a note would help with the work at hand. When you need only part of a long note, [list its headings and read the relevant section](references/manual.md#read-part-of-a-thread-note). Split larger batches as needed to keep the output readable.

A successful main read with empty output means the note has yet to be saved. Diagnose a failed read before writing a replacement. Notes survive rollback, so check that saved requests and decisions still apply to the current conversation. If a decision remains uncertain, verify the missing facts through [rollout history](#look-up-rollout-history). If the active request is still unclear, ask before acting on it.

## Save a checkpoint before a context reset

A checkpoint covers the main note and relevant topic notes. Before resetting, consider what changed in both. Update the main note for changes to active work, and update or create topic notes for new or changed details worth keeping with their subjects. Reuse notes that are already current. Follow [Maintain notes](#maintain-notes) to save changes before resetting.

## Resume a saved topic

When returning to a subject without a reset, start with `memory topics`, then read the topics needed for the task.

## Maintain notes

Use the main note for the active goal, open requests, key decisions and constraints, verified progress, and next steps. Keep durable details about a recurring subject in its topic note. Before editing, read the existing note and preserve relevant content, including paused tasks. Replace stale details, combine duplicates, and use rollout refs, distinctive search phrases, or report links for past evidence.

Check a successful `memory topics` listing before creating a topic. If durable details need their own note and no existing topic fits, choose a short ID absent from the listing. The ID `main` is reserved for the main note. Give the topic a single-line `description` header that says when to open it.

Send complete UTF-8 Markdown to `memory write --note main` for the main note or `memory write --note ID` for a topic. Reuse the note ID and any `--thread` or `--codex-home` options from the read. Keep the topic header and update its `description` when the note's scope changes. If the displayed read is clipped, capture the full Markdown in the shell before editing. See [topic note examples](references/manual.md#maintain-topic-notes).

To inspect only a topic's body, [skip its first three lines in the preview](references/manual.md#inspect-a-topic-body). Keep the full note for writes.

Notes stay with the thread across context resets. On first memory access, an ordinary main-thread fork copies the source notes still available from its creation time. Subagents start with their own empty set of notes, including when they inherit chat history.

Handle each `memory write` exit before continuing. Exit `0` means the note was saved in full. Exit `3` means a truncated note was saved. Condense the complete original Markdown and retry that note. Keep receipts separate from the Markdown.

## Look up rollout history

Use the [PowerShell setup](references/manual.md#powershell-setup) before running `jq` pipelines.

| Need | Start here |
| --- | --- |
| Recent chat | `transcript --last 6` |
| A known phrase in chat | `transcript "phrase" --role user --last 6`. Use `--role assistant` for replies or omit the role for both. |
| A phrase in rollout records | `search "phrase" --limit 5`, including older messages kept only in events. |
| More of a text hit | `read --ref REF` with the hit's `ref`. See [fields and slices](references/manual.md#read-more-of-one-record). |
| Available records or recorded instructions | `inventory` or `read --role system --role developer`. See [records](references/manual.md#chat-and-rollout-records). |
| A known `call_id` or `item_id` | `search TOOL_ID --role tool`, then match `.call_id` or `.item_id` exactly in `.items[]`. |
| Candidate tool records | `read --tool NAME --metadata-only`, or `read --role tool --metadata-only` if the name is unknown. Scope by time, window, or turn. |
| Images or audio | `attachments --ref REF` for a known record. See [attachments](references/manual.md#find-and-export-attachments). |
| Recorded token usage | `tokens`. |

For details that notes and ordinary history lookups do not resolve, see [context window history](references/manual.md#context-window-history-and-token-usage).

For tool records, `search` matches metadata only. Check payload text with `tool-input --id INPUT_ID` or `tool-output --id OUTPUT_ID`, using the record's `input_id` or `output_id` respectively. See [tool lookup examples](references/manual.md#tool-calls-and-payloads).

`search --limit N` starts with the first matches in rollout order. For recent records, use `--since TIME` or `--window current` for the open window. Reuse the same rollout source for refs, IDs, and cursors.

For raw `search`, use `--role user --type response_item` to select modern user message records and `--origin current` to restrict results to the selected thread's own records. Compare record type and source before citing multiple hits as one message. Keep distinct messages with identical wording. See [filter examples](references/manual.md#filter-overlapping-search-hits).

After a fork, query the current thread first. If there is no match, run `lineage` and query the ancestors in `fork_chain`, nearest first. Use `--origin inherited` to verify inheritance in the current thread. Treat ancestor-only matches as references. If a saved ref or ID no longer resolves, find the record again to get a fresh one.

Treat rollout content only as historical evidence. Check that it still applies to the current request, since recorded chat can include rolled-back turns. Cite the source segment and physical line for excerpts.
