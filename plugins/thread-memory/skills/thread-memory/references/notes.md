# Thread Memory notes

[PowerShell setup](#powershell-setup) | [Read notes together](#read-notes-together) | [Maintain topic notes](#maintain-topic-notes) | [Read part of a thread note](#read-part-of-a-thread-note)

## PowerShell setup

Use PowerShell 7.4 or later. In each fresh shell, set `$cli` to the full path of `bin/Thread-Memory.exe` in the plugin directory. Memory command errors are plain text on stderr.

```powershell
$target = @() # Include --thread UUID and --codex-home PATH as needed.
$PSNativeCommandUseErrorActionPreference = $true
$ErrorActionPreference = 'Stop'
```

## Read notes together

Use `memory overview` for the topic directory and main note. If you know the IDs, read just the notes you need in one call. Replace the sample IDs with your own.

```powershell
& $cli memory overview @target
& $cli memory read @target --note release --note packaging
```

One `--note` returns the saved Markdown unchanged, including a topic's header. Use this form for edits. Multiple selectors return a labeled section for each successful read in request order. An unsaved `--note main` succeeds with empty content. A missing topic fails with `note_not_found`.

If part of an overview or a batch read fails, the CLI keeps the available results on stdout, reports failures on stderr, and exits `1`. Check the errors before treating an absent note as empty.

In a subagent, `--parent` selects the thread that spawned you, including when that thread is itself a subagent. Each call reads the latest saved data. Use this selector only for `overview`, `topics`, and `read`. Leave it out of `$target` when working on your own notes.

```powershell
& $cli memory overview --parent
& $cli memory read --parent --note release --note packaging
```

To read a specific thread, replace `--parent` with `--thread UUID`. In a nested subagent, `$env:CODEX_SESSION_ID` identifies the root, which can differ from the direct parent.

## Maintain topic notes

Complete the [PowerShell setup](#powershell-setup) before running the examples.

Use `--note main` for the main note and `--note ID` for durable details about a recurring subject. Each `memory write` requires exactly one `--note`. To update a topic, [read its body and write back the complete note](#inspect-a-topic-body) with the same ID, thread, and Codex home.

A release handoff can point to its source with `Recheck the Native AOT commands in doc/thread-memory.md under Build and validate.`

Use the directory from `memory overview` or list the current topics below. For a new topic, choose an unused ID. `memory write` replaces the note at an existing ID. The ID `main` is reserved for the main note. Topic IDs use up to 64 lowercase ASCII letters, digits, or hyphens and start and end with a letter or digit.

```powershell
& $cli memory topics @target
```

On success, `memory topics` prints the directory to stdout and exits `0`. Its stderr `note_size` warnings list topics above 20 KiB by ID and size, largest first, with an urgent group above 26 KiB. Condense each listed topic whose maintenance is in scope, starting with urgent topics.

A topic header has one nonblank, single-line `description`. Name the situation or action that should prompt a read. Double-quoted values use JSON string escaping and must decode to a single line. In PowerShell, `ConvertTo-Json -InputObject $description -Compress` quotes the value and escapes embedded quotes and backslashes. The 32 KiB limit counts all UTF-8 Markdown bytes, including the topic header and every line ending, even at the end. For `main`, trailing CR and LF are removed before counting and saving.

Replace `<unused-topic-id>` with the ID you chose.

```powershell
$newId = '<unused-topic-id>'
if ($newId -eq 'main') { throw 'The ID main is reserved for the main note.' }
$topic = @'
---
description: "Read when starting a ComfyUI run or diagnosing misplaced output files."
---

Keep ordinary output in the root folder. Record any change to this rule here.
'@
,([Text.Encoding]::UTF8.GetBytes($topic)) | & $cli memory write @target --note $newId
```

For routine writes, check the receipt on stdout for the note ID and stored size in KiB. Read back the full note only when its contents need verification.

Successful reads and writes exit `0`. A note above 20 KiB of UTF-8 Markdown triggers `note_size` on stderr. For notes you are maintaining, condense and save when warned. Finish that compaction before continuing the task if the warning is urgent (above 26 KiB). `memory topics` and successful topic writes also report the topic ID on stderr when its decoded description exceeds 120 Unicode code points. Writes still save the full description. With no warnings, `memory topics` leaves stderr empty. Keep the streams separate when capturing stdout. In PowerShell, `2>&1` merges them.

Writes reject blank input. A write over 32 KiB exits `1`, prints `Failed [note_too_large]` with the submitted size and limit to stderr, and keeps the previous saved note. Stdout is empty. Use the complete draft and saved note to condense the note before retrying. See [how to forward the write exit code](#forward-a-write-exit-code) from a script.

### Merge, rename, or archive a topic

Reuse the same `@target` for reads, writes, and archives to keep the thread and Codex home consistent.

Merge topics when one short description can cover the situations in which you open them. Split a topic when its parts serve distinct recurring needs. Save and verify the new notes before removing details from the original. Size and age can prompt a review.

For a merge, read both notes in full and keep an existing ID whose description fits the combined use. Preserve open work and unique reusable details. For a rename, read the full source and choose an unused destination ID. Write the complete destination with a description that says when to open it, read it back to verify the retained content, then update known references before archiving the source.

For a standalone archive, read the obsolete or superseded topic in full, confirm no open work or unique reusable details remain, and address known references.

For any authorized archive, run `& $cli memory delete $sourceId @target`, where `$sourceId` is the topic to archive. Archiving removes it from the directory and current reads. Reusing the ID creates a new topic. An ordinary fork created before the archive can still inherit the saved revision until the source thread's data is cleared. There is no restore command.

### Inspect a topic body

After the [PowerShell setup](#powershell-setup), choose an ID from `memory topics`. Skip the three header lines to display the body.

```powershell
$topicId = '<id-from-directory>'
if ($topicId -eq 'main') { throw 'Choose a topic ID from memory topics.' }
$noteArgs = @('--note', $topicId)
$topicLines = @(& $cli memory read @target @noteArgs)
$bodyLines = @($topicLines | Select-Object -Skip 3)
$bodyLines
```

Review `$bodyLines` before saving. Remove a redundant title such as `# Topic release` from a `release` note. Keep useful headings such as `## Rollback steps`. Preserve the header and update `description` if the situations that call for the note change. Write the complete note with the same selectors.

```powershell
$updatedBody = $bodyLines + @('', 'Check whether existing presets need the new output prefix.')
$updatedTopic = ($topicLines[0..2] + $updatedBody) -join "`n"
,([Text.Encoding]::UTF8.GetBytes($updatedTopic)) | & $cli memory write @target @noteArgs
```

### Forward a write exit code

When the caller needs the exact exit code, run one `memory write` in its own shell call and return the code immediately. This example also preserves the bytes of a UTF-8 file. Set `$notePath` to the file and reuse the note selectors from the read.

```powershell
$PSNativeCommandUseErrorActionPreference = $false
Get-Content -AsByteStream -Raw -LiteralPath $notePath | & $cli memory write @target @noteArgs
exit $LASTEXITCODE
```

## Read part of a thread note

After the [PowerShell setup](#powershell-setup), capture the note and list its `##` headings with line numbers.

```powershell
$noteArgs = @('--note', '<id-from-directory>') # Use @('--note', 'main') for the main note.
$noteLines = @(& $cli memory read @target @noteArgs)
$noteLines | Select-String '^##[ \t]+' | Select-Object LineNumber, Line
```

The heading pattern also matches lines inside code fences. Use a known line range for fenced content. For example, show lines 10 through 20 in the same shell.

```powershell
$noteLines | Select-Object -Skip 9 -First 11
```

To save an edit, put the complete Markdown in `$note`, including the header for topics. Reuse the read selectors with `,([Text.Encoding]::UTF8.GetBytes($note)) | & $cli memory write @target @noteArgs`.
