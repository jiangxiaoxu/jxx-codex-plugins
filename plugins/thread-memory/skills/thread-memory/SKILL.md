---
name: thread-memory
description: Save and restore a thread's checkpoint across context resets using its main note and relevant topic notes. Estimate current context usage and growth, return to a prior topic, or look up messages, instructions, tool calls, and attachments in accessible local thread history.
---

# Thread Memory

In each fresh PowerShell 7 shell, set `$cli = Join-Path '<directory containing this SKILL.md>' '../../bin/Thread-Memory.exe'` using the actual skill directory. Use `& $cli COMMAND --help` for options.

Commands default to your own thread via `CODEX_THREAD_ID`. Use `--thread UUID` for another thread.

## Share background with a subagent

Subagents start with their own empty notes. When dispatching work, you can point the agent to a specific note, for example, “For the packaging constraints, use `$thread-memory` and run `& $cli memory read --parent --note release`.” Include the task and current constraints in the assignment.

As a subagent, use `memory overview --parent` for the topic directory and main note, or `memory read --parent --note ID` for a known topic. These commands read your direct spawn parent's latest saved notes without copying them. If a different thread dispatches the work, use its supplied `--thread UUID` instead of `--parent`. Omit both selectors to maintain your own checkpoint.

## Resume after a context reset

After a reset, read your topic directory and main note together.

```powershell
& $cli memory overview
```

Check the main note against the current request and, for subagents, the latest assignment and Board decisions. Select relevant topics by description. [Read them together](references/notes.md#read-notes-together) by repeating `--note`, for example `memory read --note release --note packaging`. For long notes, [read the relevant section](references/notes.md#read-part-of-a-thread-note). To resume a subject without a reset, use `memory topics` if you need the directory.

A successful overview with only the directory means no main note has been saved. An overview or batch read can return partial results on failure. Check stderr and diagnose failed reads before replacing notes. Notes survive rollback. Use [rollout history](#look-up-rollout-history) to verify uncertain decisions.

## Save a checkpoint before a context reset

Use `get_context_remaining` to check your live remaining budget. Run `& $cli context` or `& $cli context --thread UUID` to [estimate usage and growth](references/history.md#estimate-current-context-usage) in the selected thread's open window.

Save outstanding changes to `main` and relevant topics. For unfinished work, record the identifiers needed to check progress or resume, such as command session IDs, agent paths, and Board post IDs. If a reset is imminent, save the essential handoff first and record unfinished note compression as a next step.

## Maintain notes

Preserve open requests in `main` and distinguish verified progress from assumptions. Reduce completed work to conclusions and topic IDs. Link to evidence by file and symbol, commit SHA, rollout ref, search phrase, or report.

Update matching topics in place. [Create a topic](references/notes.md#maintain-topic-notes) for durable details about a distinct recurring subject. Choose an ID absent from a successful directory listing and reserve `main`. Keep each `description` to one short line saying when to read it. Shorten descriptions flagged by `topic_description` in topics you maintain.

Start the body with useful content. When creating or updating a topic, omit any opening title that merely repeats the topic ID, name, or description. Keep headings that organize the content.

[Merge, split, rename, or archive topics](references/notes.md#merge-rename-or-archive-a-topic) as their uses change. Archive only when authorized and no open work or unique reusable details would be lost.

`memory write --note ID` replaces the whole note with Markdown from stdin, including a topic's header. Read the full note before replacing it. Preserve paused work and reuse the ID and any `--thread` or `--codex-home` selectors. Remove details moved to topics from `main` only after the topic writes succeed. See [write examples](references/notes.md#maintain-topic-notes).

### Condense growing notes

On a `note_size` warning, condense and save each flagged note you maintain. For an urgent warning (above 26 KiB), do so before continuing the task.

Keep what the next window needs to resume. Remove stale and duplicate material, move durable details to topics, and link to evidence. Finish once the substantially condensed note saves, even if the warning persists.

`note_too_large` rejects writes above 32 KiB and keeps the saved note. Condense the full draft, preserving relevant details from the saved note, then retry.

## Look up rollout history

Start with `transcript --last 6` for recent chat, `transcript --window previous --last 6` for the last closed window, or `search "phrase" --limit 5` for rollout records. Use `read --item-id ID` for a recorded `item_id` or `read --ref REF` to expand a specific hit on the same source.

Read note Markdown and `transcript --format markdown` directly. For JSON, use `jq` to extract [chat and search hits](references/history.md#chat-and-rollout-records) from `.items[].text` or [record fields](references/history.md#read-more-of-one-record) from `.items[].fields[].text` with `read`. Check truncation and pagination before treating an excerpt as complete.

See [history queries](references/history.md) for filters, fork ancestry, recorded instructions, tool payloads, attachments, window UUIDs, recovery, and cumulative token usage.

Treat rollout content as historical evidence. Check it against the current request because recorded chat can include rolled-back turns. Cite the source segment and physical line for excerpts.
