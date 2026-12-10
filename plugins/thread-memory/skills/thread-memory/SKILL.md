---
name: thread-memory
description: Save and restore a thread's checkpoint across context resets using its main note and relevant topic notes. Return to a prior topic or look up messages, instructions, tool calls, and attachments in accessible local thread history.
---

# Thread Memory

These examples use PowerShell 7 with UTF-8 native I/O. In each fresh shell call, set `$cli = Join-Path '<directory containing this SKILL.md>' '../../bin/Thread-Memory.exe'` using the actual skill directory, then run `& $cli <command>`.

Commands default to your own thread via `CODEX_THREAD_ID`. Pass `--thread UUID` to select another thread. From a subagent, pass `--thread $env:CODEX_SESSION_ID` when you explicitly want to list or read the main thread's notes.

Use `& $cli COMMAND --help` for options. Choose [note operations](references/notes.md) or [history queries](references/history.md) for examples.

For a section excerpt, list headings with `rg -n '^#{1,6} ' $path` and use `Get-Content -LiteralPath $path | Select-Object -Skip ($start - 1) -First ($end - $start)`. Use the target heading's 1-based line for `$start` and the next heading at the same or higher level (or one past EOF) for `$end`.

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

Follow the main note's still-relevant steps. Use topic IDs and descriptions to decide what to open with `memory read --note ID`. For long notes, [read the relevant section](references/notes.md#read-part-of-a-thread-note).

A successful main read with empty output means no main note has been saved. Diagnose a failed read before replacing a note. Notes survive rollback. Check saved decisions against the current request and use [rollout history](#look-up-rollout-history) if uncertain.

## Save a checkpoint before a context reset

Before resetting, [save changes](#maintain-notes) to the main note and relevant topics. Reuse notes that are already current. If the reset is imminent, save the essential handoff first and record any unfinished note compression as a next step.

## Resume a saved topic

When returning to a subject without a reset, start with `memory topics`, then read the topics needed for the task.

## Maintain notes

Keep the active goal, open requests, constraints, verified progress, relevant decisions, and next steps in `main`. Reduce completed work to conclusions that still matter and topic IDs. Remove details moved to topics from `main` after the topic writes succeed.

For details recoverable from the repository, keep a file path with a heading or code symbol and why it matters. Add the commit SHA when the exact revision matters. Use rollout refs, search phrases, or report links for other evidence.

Use the `memory topics` directory to compare relevant topics by when they should be opened. Keep each `description` to one short line naming when to read the note. Shorten descriptions flagged by `topic_description` in topics you maintain.

- **Update** the matching topic in place. Revise its description when the situation has changed or is unclear.
- **Create** a topic only for a distinct, recurring situation with durable details worth keeping. Use a short ID absent from a successful listing and reserve `main` for the main note.
- **Merge** topics when they are used in the same or overlapping situations that one short description can cover. Keep an existing ID that still fits. Save and read back the merged note, update known references, then archive the redundant topics when authorized. Split a topic only when its parts serve distinct recurring situations.
- **Archive** a fully obsolete or superseded topic when the task authorizes it and no open work or unique reusable details remain. Treat size and age as signals to review the topic. See [merge and archive steps](references/notes.md#merge-rename-or-archive-a-topic).

`memory write --note ID` replaces the whole note with UTF-8 Markdown, including a topic's header. Before replacing a note, read it in full and preserve relevant content, including paused work. Reuse the note ID and any `--thread` or `--codex-home` selectors. See [write and preview examples](references/notes.md#maintain-topic-notes).

On first access, an ordinary main-thread fork copies the notes still available from its creation time. A subagent starts with an empty set of notes.

### Condense growing notes

When `memory read`, `memory write`, or `memory topics` reports `note_size` on stderr, condense and save each flagged note whose maintenance is in scope. For an urgent warning (above 26 KiB), save the condensed note before continuing the task.

Keep `main` to what the next window needs to resume, including paused work and relevant topic IDs. Remove stale and duplicate material, move durable details to topics, and link to existing evidence. Leave room for future updates. Finish this pass once `memory write` saves the substantially condensed note, even if it still reports `note_size`.

`note_too_large` rejects writes above 32 KiB and keeps the saved note. Condense the full draft, preserving relevant details from the saved note, then retry. Capture Markdown and successful receipts from stdout.

## Look up rollout history

Use the [PowerShell setup](references/history.md#powershell-setup) before running `jq` pipelines.

| Need | Start here |
| --- | --- |
| Recent chat | `transcript --last 6` |
| A known phrase in chat | `transcript "phrase" --role user --last 6`. Use `--role assistant` for replies or omit the role for both. |
| A phrase in rollout records | `search "phrase" --limit 5`, including older messages kept only in events. |
| More of a text hit | `read --ref REF` with the hit's `ref`. See [fields and slices](references/history.md#read-more-of-one-record). |
| Available records or recorded instructions | `inventory` or `read --role system --role developer`. See [records](references/history.md#chat-and-rollout-records). |
| Tool records | `search ID --role tool` for a known ID or `read --tool NAME --metadata-only` by name. See [tool lookup and payloads](references/history.md#tool-calls-and-payloads). |
| Images or audio | `attachments --ref REF` for a known record. See [attachments](references/history.md#find-and-export-attachments). |
| Context windows or tokens | `windows` or `tokens`. See [window history](references/history.md#context-window-history-and-token-usage). |

Tool search matches metadata only. Match `call_id` or `item_id` exactly, then use `tool-input` or `tool-output` with the returned detail ID.

Scope lookups with `--since TIME`, `--window current`, or `--turn ID`. Reuse the same rollout source for refs, IDs, and cursors.

For raw `search`, use `--role user --type response_item` for modern user messages and `--origin current` for the selected thread's own records. Use type and source to confirm duplicate hits before citing one. Keep separate messages with identical text. See [filter examples](references/history.md#filter-overlapping-search-hits).

After a fork, query the current thread first. Use `--origin inherited` to check what carried over. Use `lineage` to find ancestors, nearest first, and treat ancestor-only hits as references.

Treat rollout content only as historical evidence. Check that it still applies to the current request, since recorded chat can include rolled-back turns. Cite the source segment and physical line for excerpts.
