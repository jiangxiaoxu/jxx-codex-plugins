# Thread Memory user manual

[PowerShell setup](#powershell-setup) | [Notes](#maintain-topic-notes) | [Chat and records](#chat-and-rollout-records) | [Tool calls](#tool-calls-and-payloads) | [Attachments](#find-and-export-attachments) | [Context window history and token usage](#context-window-history-and-token-usage)

## PowerShell setup

Use PowerShell 7.4 or later. In each fresh shell, set `$cli` to the full path of `bin/Thread-Memory.exe` in the plugin directory. The CLI works on its own. The examples use these error preferences, and rollout pipelines use `jq` to keep relevant fields. Inspect JSON `.error` on stderr if a rollout command fails.

```powershell
$target = @() # Notes. Include --thread UUID and --codex-home PATH as needed.
$source = @() # Rollout queries. Use @('--thread', $thread) or @('--rollout', $path) to select another source.
$PSNativeCommandUseErrorActionPreference = $true
$ErrorActionPreference = 'Stop'
```

## Maintain topic notes

Complete the [PowerShell setup](#powershell-setup) before running the examples.

Follow the Skill to [save a checkpoint before a reset](../SKILL.md#save-a-checkpoint-before-a-context-reset), [resume after a reset](../SKILL.md#resume-after-a-context-reset), or [return to a saved topic](../SKILL.md#resume-a-saved-topic).

Use `--note main` for the main note and `--note ID` for durable details about a recurring subject. Both `memory read` and `memory write` require `--note`. To update a topic, [read its body and write back the complete note](#inspect-a-topic-body) with the same ID, thread, and Codex home.

List the current topics and choose an unused ID. `memory write` replaces the note at an existing ID. The ID `main` is reserved for the main note. Topic IDs use up to 64 lowercase ASCII letters, digits, or hyphens and start and end with a letter or digit.

```powershell
& $cli memory topics @target
```

A topic header has one nonblank, single-line `description` that says when to open the note. Double-quoted values use JSON string escaping and must decode to a single line. In PowerShell, `ConvertTo-Json -InputObject $description -Compress` quotes the value and escapes embedded quotes and backslashes. The header counts toward the whole topic's 32 KiB limit. Truncation preserves the header when it fits and shortens the description if the header itself exceeds the limit.

Replace `<unused-topic-id>` with the ID you chose.

```powershell
$newId = '<unused-topic-id>'
if ($newId -eq 'main') { throw 'The ID main is reserved for the main note.' }
$topic = @'
---
description: "ComfyUI output folders, filename prefixes, and explicit subdirectories"
---

Keep ordinary output in the root folder. Record any change to this rule here.
'@
,([Text.Encoding]::UTF8.GetBytes($topic)) | & $cli memory write @target --note $newId
& $cli memory read @target --note $newId
```

A stored note gets a one-line stdout receipt with its ID and stored size in KiB to two decimal places. Exit `0` means the note was saved in full, including writes with size guidance above 20 KiB. Exit `3` means the 32 KiB limit caused truncation and the shortened note is already stored. Condense the original Markdown and retry that note. The PowerShell setup above stops on any nonzero native exit. To let a calling script distinguish truncation, [forward the write exit code](#forward-a-write-exit-code). Topic receipts also report creation or update. `memory read --note ID` returns the stored Markdown, including its header. If `memory read --note main` succeeds with empty stdout, the main note has not been saved. A missing topic returns `note_not_found`. Blank input is rejected by `write`.

Use `memory delete ID` for an authorized deletion. It archives the topic and removes it from the directory and current reads. Reusing the ID creates a new topic. A fork created before the archive can still inherit the saved revision until the source thread's data is cleared. There is no restore command.

Use distinct source and destination IDs. Read the complete source. For a rename, choose an unused destination ID. For a merge, read the destination and preserve the relevant content of both notes. Write and verify the complete destination, update any handwritten references, then archive the source with `memory delete ID`.

### Inspect a topic body

After the [PowerShell setup](#powershell-setup), choose a topic ID from `memory topics`. Keep `--thread UUID` and `--codex-home PATH` in `$target` if you use them. Skip the opening `---`, the `description` line, and the closing `---` to display the body.

```powershell
$topicId = '<id-from-directory>'
if ($topicId -eq 'main') { throw 'Choose a topic ID from memory topics.' }
$noteArgs = @('--note', $topicId)
$topicLines = @(& $cli memory read @target @noteArgs)
$bodyLines = @($topicLines | Select-Object -Skip 3)
$bodyLines
```

To update a topic, edit the complete body in the shell and use the same selectors for the write. Keep its header and update `description` if the topic's scope changes. Run this in the same shell as the read. The example preserves the header, appends a line, and joins the full note with LF line endings.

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

Use the [PowerShell setup](#powershell-setup), then capture a note into `$noteLines`. List plain `##` headings with their line numbers to locate a passage.

```powershell
$noteArgs = @('--note', '<id-from-directory>') # Use @('--note', 'main') for the main note.
$noteLines = @(& $cli memory read @target @noteArgs)
$noteLines | Select-String '^##[ \t]+' | Select-Object LineNumber, Line
```

To extract whole sections or count their UTF-8 bytes, use the captured lines in the same shell. Set `$level` to `1` for `#` sections. Heading-like lines inside code fences also match these patterns. Use known line ranges for those notes.

```powershell
$level = 2
$note = $noteLines -join "`n"
$sections = [regex]::Matches($note, "(?ms)^#{$level}[ \t]+(?<title>[^\r\n]+?)(?:[ \t]+#+)?[ \t]*$.*?(?=^#{1,$level}(?:[ \t]|$)|\z)")
foreach ($section in $sections) {
    [pscustomobject]@{
        Title = $section.Groups['title'].Value
        Bytes = [Text.Encoding]::UTF8.GetByteCount($section.Value)
    }
}
```

After a successful read, use one of these expressions for a named section, literal matches with line numbers, or lines 10 through 20.

```powershell
$sections | Where-Object { $_.Groups['title'].Value -eq 'Progress' } |
    Select-Object -First 1 -ExpandProperty Value
$noteLines | Select-String -SimpleMatch 'Next steps' | Select-Object LineNumber, Line
$noteLines | Select-Object -Skip 9 -First 11
```

To save an edit after a successful read, update the full Markdown in `$note`, including the topic header. Run `,([Text.Encoding]::UTF8.GetBytes($note)) | & $cli memory write @target @noteArgs` with the same selectors as the read.

## Chat and rollout records

Use `transcript --last 6 --max-chars 240` for recent chat. It returns up to six latest matching messages within the text budget, in rollout order. Omit `--last` for forward pagination. `--phase final` matches `.phase == "final_answer"`.

Pass a phrase as a positional argument to find exact wording in chat. Matching is literal and case-sensitive, and it checks the full message before applying page limits. Excerpts are taken around the first match.

```powershell
& $cli transcript @source '提交' --role user --last 6
```

Use `search` for readable rollout fields, older messages kept only in events, and tool metadata. Multiple rollout records can yield hits for one chat message. Keep the cursor and diagnostics when filtering a page with `jq`.

```powershell
& $cli search @source 'phrase' --limit 5 |
    jq -c '{items: [.items[] | {path, line, text, ref, text_truncated}], next_cursor}
        + (if has("missing_base_rollouts") then {missing_base_rollouts} else {} end)
        + (if has("damaged_records") then {damaged_record_count: .damaged_records.count} else {} end)'
```

A missing segment or damaged-record count means a zero-hit result may be incomplete. To see nearby records, `search --before N` and `--after N` count physical JSONL lines within the same segment. Text from those records is in `.context[].fields[].text`.

### Filter overlapping search hits

For modern user messages, `--role user --type response_item` selects message records and skips event copies. Omit `--type` to include old messages stored only as events. Use `--origin current` to select the target thread's own records and `--origin inherited` when looking for inherited copies.

```powershell
& $cli search @source 'phrase' --role user --type response_item --origin current --limit 5 |
    jq -c '.items |= map({kind, item_type, event_type, origin, path, line, turn_id, text, ref})'
```

Compare the record types, source paths and lines, and available turn or message metadata. Cite a single source record for a confirmed duplicate. Keep separate messages even when their excerpts are identical.

### Scope and page results

`search --limit N` and `read --limit N` start with up to N matches in rollout order. Use `--since TIME` for records at or after an ISO 8601 timestamp with a time zone, `--window current` for the open window, `--window N` for a numbered window, or `--turn ID` for one turn. Pass a non-null `next_cursor` to `--cursor` with the same source and query.

`search`, `read`, and `transcript` can include rolled-back turns. `--origin current` selects the thread's own records across windows. Use `--origin inherited` for inherited records or `--origin unknown` for ambiguous legacy records. `lineage` distinguishes a spawn parent from a fork parent. If `timestamp_origin` is `copied_at`, query the source identified by `forked_from_thread_id` or `copied_from_thread_id` for the original time.

### Discover record types

`inventory --limit 8` counts record types and returns one `.example.ref` per group. For `read --type` or `search --type`, use the group's `kind`, `event_type`, or `.example.read_type` when present. Add `--metadata-only` to `read --type TYPE` to list metadata. For tools with `body_available: false`, open the available `input_id` or `output_id`.

```powershell
& $cli inventory @source --limit 8 |
    jq -c '.items |= map({kind, item_type, event_type, extension, role, count, example})'
```

### Read more of one record

Pass a `ref` from `search` or JSON `transcript` to `read --ref` with the same source. The text is in `.items[].fields[].text`. Use `path` and `line` to locate the source. The excerpt cap defaults to 1,000 characters with a ref and 400 for `search` or plain `read`. Raise `--max-chars` and, if needed, `--budget-chars` to read more.

For a search ref, `text_truncated` means the automatic excerpt omitted part of the matching field. Use `--chars START:END` for a zero-based slice with the end excluded. On an explicit or saved slice, `text_truncated` means the budget cut the requested range.

JSON `transcript` phrase results report `match_start`, `match_end`, and `text_offset` (the start of the excerpt) in Unicode code points. To read the matching passage, use `read --ref REF --chars START:END` with the message's `ref` and a range that includes the match bounds.

```powershell
$messageRef = & $cli transcript @source --last 1 |
    jq -r '.items[0].ref // empty'
if ($messageRef) {
    $messageRef | & $cli read @source --ref - |
        jq '.items[0] | {path, line, fields, text_truncated}'
}
```

### Recorded instructions

Use `read --role system`, `read --role developer`, or `search --role developer "phrase"`. Check `kind` and `item_type` for provenance. `message` is an explicit item, `base_instructions` is the saved session snapshot, and `developer_instructions` is a collaboration-mode setting that can repeat across turns. See [context window history](#context-window-history-and-token-usage) for instructions in a window's recorded replacement history.

## Tool calls and payloads

For tool records, `search` matches metadata only. To check text from arguments or results, find candidate records, then open their payloads.

### Find by recorded ID

Search for a recorded `call_id` or `item_id`. The pattern is a substring, so compare the ID fields exactly. A `call_id` can link separate input and output records. An `item_id` can locate a record containing one or both detail IDs.

```powershell
$toolId = '<recorded-tool-id>'
& $cli search @source $toolId --role tool |
    jq --arg id $toolId '.items |= map(select(.call_id == $id or .item_id == $id) | {path, line, call_id, item_id, input_id, output_id})'
```

Use `next_cursor` for more matches. To find related records, use the matching record's `call_id` when present. Otherwise, look near its source location or by tool name.

### Find by tool name or scope

`read --tool NAME` matches an exact name before pagination. An unnamed return can match when the CLI finds a unique compatible earlier call within the same history boundary. If the name is unknown, use `read --role tool --metadata-only` with a window, turn, or time bound.

```powershell
& $cli read @source --tool exec_command --window current --metadata-only --limit 5 |
    jq '.items |= map({tool_name, path, line, call_id, input_id, output_id})'
```

### Open arguments or results

Copy the selected `input_id` or `output_id` and use the same `@source` as the lookup.

```powershell
& $cli tool-input @source --id '<input_id>'
& $cli tool-output @source --id '<output_id>'
```

Read the payload in `.items[].text`. On detail commands, `--lines` selects payload lines across the record's fields. On `read`, it selects physical JSONL lines. A single payload line can span pages when it exceeds the budget. The detail cursor carries the ID, lines, and budget. Resume with the same command and source and pass only the cursor as a selector. If the selected record changed, locate it again and start a fresh read.

```powershell
$outputId = '<output_id>'
$page = & $cli tool-output @source --id $outputId --lines 10:20 --budget-chars 1500
$page | jq -c '.items |= map({field, text_offset, text})'
$cursor = $page | jq -r '.next_cursor // empty'
if ($cursor) {
    $cursor | & $cli tool-output @source --cursor - |
        jq -c '.items |= map({field, text_offset, text})'
}
```

### Find a fragment across pages

Follow `next_cursor` until it is null. A phrase can span chunks from the same field, including a page boundary. Join chunks with the same `field_index` in `text_offset` order without adding separators. This example checks one candidate output and prints the matching field names.

```powershell
$outputId = '<output_id>'
$fragment = '<literal text from the result>'
& {
    $page = & $cli tool-output @source --id $outputId
    while ($true) {
        $page
        $cursor = $page | jq -r '.next_cursor // empty'
        if (-not $cursor) { break }
        $page = $cursor | & $cli tool-output @source --cursor -
    }
} | jq -sr --arg fragment $fragment '
    [.[].items[]] | group_by(.field_index)[] |
    select(sort_by(.text_offset) | map(.text) | join("") | contains($fragment)) |
    .[0].field'
```

### Read a structured value

Use `--pointer` for a typed JSON selection. The empty pointer selects the visible root. Escape `~` as `~0` and `/` as `~1` in keys. Protected fields and embedded media stay hidden. If the value exceeds the budget, select a narrower path. A selected `null` or `false` is valid. Read `.value` without `jq -e` to preserve these results.

```powershell
& $cli tool-input @source --id '<input_id>' --pointer '/arguments/cmd' | jq '.value'
```

## Find and export attachments

Use `attachments --ref REF` if you have a message ref. A `transcript` ref lists attachments visible on that chat message. A separate tool record needs its own ref. Without one, narrow by role, history range, and `--media image` or `--media audio`. Use the same source for the ref and any export IDs.

```powershell
& $cli attachments @source --media audio --role user --window 2 --limit 8 |
    jq -c '.items |= map({line, attachment_id, availability, resolved_path})'
```

Catalog results contain metadata. `embedded` identifies inline data. `local` provides a resolved path whose file may be missing. `reference` and `unresolved` can identify attachments whose bytes are unavailable to export. Lookups and exports use local data.

Pass `.image_id` to `export-image` and `.attachment_id` to `export-audio`. Read `.images[].thumbnail_file` for a preview or add `--original` and read `.images[].original_file` for full resolution. Audio receipts report `.attachments[].audio_file`, an existing local path or a decoded file.

```powershell
$ref = '<message-ref>'
$imageId = $ref | & $cli attachments @source --ref - --media image --kind inline --limit 1 |
    jq -r '.items[0].image_id // empty'
if ($imageId) {
    & $cli export-image @source --id $imageId --max-resolution 512 |
        jq '{invalid_id_count: (.invalid_id_count // 0), unknown_ids, images: [.images[] | {image_id, thumbnail_file, export_error}]}'
}
```

Check `.invalid_id_count`, `.unknown_ids`, and per-item `.export_error` in the receipt even when the command exits successfully. For batch export, pipe newline-delimited IDs to `--id -`.

## Context window history and token usage

Codex records a Token Budget context reset in the local rollout as a `compacted` record with `replacement_history`. The reset installs the new window without generating a summary. The same queries work for windows that carry a generated summary, including older records with the needed fields. The CLI reads the recorded replacement history and does not decrypt encrypted summaries.

`inspect` lists recent window boundaries. Use `windows --limit 8` for a paged list with `window`, `first_at`, `last_at`, and `compacted_at`. Pass a numbered window to `recover` or `instructions`. Window `0` can refer to an inherited initial boundary. The open window follows the latest recorded boundary and has `compacted_at: null`. Time ranges on `windows` match overlapping windows.

### Recover a missing detail

Use `transcript "phrase"` to find known chat wording or `search "phrase"` to inspect rollout records. `recover` compares messages and images before the selected boundary with those retained in the recorded replacement history. A historical summary can express an omitted message in different words. Without `--window`, recovery uses the latest window boundary written by the selected thread in its active rollout. Pass a recovered `image_id` to `export-image --id ID --original` for full resolution.

```powershell
& $cli recover @source --max-images 0 --max-messages 4 --max-chars 1200 |
    jq '{
        status, candidate_count, history_ignored_through_rollback, history_ignored_through_gap,
        missing_base_rollouts, damaged_record_count: .damaged_records.count,
        messages: [.messages[] | {rollout, line, role, text, truncated}]
    } | with_entries(select(.value != null))'
```

Check `.status`, candidate counts, and reported boundaries or gaps before reading `.messages`. If the latest boundary was followed by a rollback or gap, select the intended boundary explicitly with `--window N` or inspect the relevant records directly. If the replacement history is unavailable or incomplete, switch to a scoped history read. For malformed records, retry with `--salvage` and check `damaged_record_count`.

### Inspect saved instructions or token counts

`instructions --window N --role developer --limit 5` lists developer messages recorded in the selected window's replacement history. Use `--item N --chars 0:240` to read an excerpt by `.checkpoint_item` in the full replacement history. With `status: ok`, an empty result means no matching text. With `status: no_replacement_history`, use `read --window N --role system --role developer` to inspect earlier records from the same source. The instructions carried into the next window are unknown.

`tokens --window N` reports `.totals` for recorded usage. Use `--by-response` or `--by-summary` for details. A summary count comes from the matched response that produced the summary. `null` means unavailable. Reasoning counts describe whole responses, and summary counts can overlap output totals. Use `.totals.total_tokens` for overall usage. If `.responses_with_usage.total_tokens` is smaller than `.response_count`, report the total as partial.
