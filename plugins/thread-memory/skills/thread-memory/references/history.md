# Thread Memory history

[PowerShell setup](#powershell-setup) | [Chat and rollout records](#chat-and-rollout-records) | [Tool calls](#tool-calls-and-payloads) | [Attachments](#find-and-export-attachments) | [Context window history and token usage](#context-window-history-and-token-usage)

## PowerShell setup

Use PowerShell 7.4 or later. In each fresh shell, set `$cli` to the full path of `bin/Thread-Memory.exe` in the plugin directory. The example pipelines use `jq` to keep relevant fields. Inspect JSON `.error` on stderr if a rollout command fails.

```powershell
$source = @() # Use @('--thread', $thread) or @('--rollout', $path) to select another source.
$PSNativeCommandUseErrorActionPreference = $true
$ErrorActionPreference = 'Stop'
```

## Chat and rollout records

Use `transcript --last 6 --max-chars 240` for recent chat. It returns up to six latest matching messages within the text budget, in rollout order. Omit `--last` for forward pagination. `--phase final` matches `.phase == "final_answer"`.

Pass a phrase to search the full message before paging. Matching is literal and case-sensitive by default. Add `-i` or `--ignore-case` with a phrase to ignore case. Excerpts show the first match. Use `--role user` for requests, `--role assistant` for replies, or omit the role for both.

Read `transcript --format markdown` directly. For JSON, narrow the query first, then use `jq` to keep only the fields you need.

| Command | Text | Check for omitted text |
| --- | --- | --- |
| `transcript` | `.items[].text` | Positive `omitted_chars`. The key is absent for a complete message. |
| `search` | `.items[].text` | `text_truncated` on the matching field. |
| `read --item-id` or `read --ref` | `.items[].fields[].text` | `text_truncated` on the record. |

```powershell
$chat = & $cli transcript @source 'Native AOT' -i --role user --last 4 --max-chars 240
$chat | jq -c '.items |= map({timestamp, path, line, text, omitted_chars: (.omitted_chars // 0), ref})'
```

To print just one complete message from that page, copy its `ref`. If the ref is missing from the page or the message is clipped, `jq -e` exits nonzero. [Reopen the ref](#read-more-of-one-record) for a longer excerpt.

```powershell
$chat | jq -er --arg ref '<selected-ref>' '.items[] | select(.ref == $ref and (.omitted_chars // 0) == 0) | .text'
```

Use `search` for readable rollout fields, older messages kept only in events, and tool metadata. A single chat message can appear in multiple records.

### Filter overlapping search hits

For modern user messages, `--role user --type response_item` selects message records and skips event copies. Omit `--type` to include old messages stored only as events. Use `--origin current` for the target thread's own records or `--origin inherited` for inherited records.

```powershell
& $cli search @source 'phrase' --role user --type response_item --origin current --limit 5 |
    jq -c '.items |= map({kind, item_type, item_id, path, line, field_index, text, ref, text_truncated})'
```

Compare the record types, source paths and lines, and available turn or message metadata. Cite one source for a confirmed duplicate and keep distinct messages with identical excerpts.

### Scope and page results

`search --limit N` and `read --limit N` start with up to N matches in rollout order. Use `--since TIME` for records at or after an ISO 8601 timestamp with a time zone, [`--window`](#context-window-history-and-token-usage) for a context window, or `--turn ID` for one turn. Pass a non-null `next_cursor` to `--cursor` with the same source and query.

The `jq` projection above keeps `next_cursor` and diagnostics. Check `missing_base_rollouts` and `damaged_records.count` before treating zero hits as definitive. `search --before N` and `--after N` count physical JSONL lines within the same segment. Nearby text is in `.context[].fields[].text`.

`search`, `read`, and `transcript` can include rolled-back turns. After a fork, query the current thread first. Use `--origin inherited` to check what carried over and `--origin unknown` for ambiguous legacy records. `lineage` distinguishes a spawn parent from a fork parent and lists fork ancestors nearest first. Treat ancestor-only hits as references. If `timestamp_origin` is `copied_at`, query the source identified by `forked_from_thread_id` or `copied_from_thread_id` for the original time.

### Discover record types

`inventory --limit 8` counts record types and returns one `.example.ref` per group. For `read --type` or `search --type`, use the group's `kind`, `event_type`, or `.example.read_type` when present. Add `--metadata-only` to `read --type TYPE` to list metadata. For tools with `body_available: false`, open the available `input_id` or `output_id`.

```powershell
& $cli inventory @source --limit 8 |
    jq -c '.items |= map({kind, item_type, event_type, extension, role, count, example})'
```

### Read more of one record

Pass the full, case-sensitive `item_id` to `read --item-id ID`. If the ID is missing or `null`, use the record's `ref`. Multiple records can share an ID, so compare their locations or narrow the scope with `--window` or `--turn`.

```powershell
$query = @('--item-id', '<item_id>', '--limit', '4', '--max-chars', '160')
$page = & $cli read @source @query
$page | jq -c '.items |= map({path, line, turn_id, ref, text_truncated, fields})'
```

An empty `items` array means no match in the scanned scope. Check [coverage diagnostics](#scope-and-page-results). For more occurrences, set `$cursor = $page | jq -r '.next_cursor // empty'`. While it has a value, fetch `$page = $cursor | & $cli read @source @query --cursor -` and repeat the projection and cursor check.

Use `read --ref` on the same source to reopen a specific occurrence, including one without an ID. To extract one complete text field, replace `0` with its displayed `field_index` (always `0` for a transcript ref). This example fails if the field is absent or only a slice is available.

```powershell
& $cli read @source --ref '<selected-ref>' |
    jq -er --argjson index 0 '.items[].fields[] |
        select(.field_index == $index and .text_offset == 0 and (.text | length) == .text_total_chars) | .text'
```

The excerpt cap defaults to 1,000 characters with a ref and 400 for `search` or plain `read`. Raise `--max-chars` and, if needed, `--budget-chars` to read more.

For a search ref, `text_truncated` means the automatic excerpt omitted part of the matching field. Use `--chars START:END` for a zero-based slice with the end excluded. On an explicit or saved slice, `text_truncated` means the budget cut the requested range.

JSON `transcript` phrase results report `match_start`, `match_end`, and `text_offset` (the start of the excerpt) in Unicode code points. A plain `read --ref` starts at the beginning of a transcript message. To reopen a match deep in a long message, use `--chars` with the match bounds and any surrounding text you need.

```powershell
$hit = & $cli transcript @source 'Native AOT' -i --last 1 |
    jq -r '.items[] | .ref, "\([0, .match_start - 200] | max):\(.match_end + 200)"'
if ($hit) {
    $hit[0] | & $cli read @source --ref - --chars $hit[1] |
        jq '.items[] | {path, line, fields, text_truncated}'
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

`inspect` lists recent window boundaries. Use `windows --limit 8` for a paged list with `window`, `window_id`, `first_at`, `last_at`, and `compacted_at`. Time ranges on `windows` match overlapping windows.

| Selector | Scope |
| --- | --- |
| `--window current` | The open window after the latest boundary, with `compacted_at: null`. |
| `--window previous` | The last closed window in the selected history, even if inherited. |
| `--window N` | A closed window by number. Window `0` can identify an inherited initial boundary. |
| `--window UUID` | The window with that hyphenated `window_id`. Use a number or relative selector if the ID is `null`. |

For a specific window, copy its UUID from Codex's `<context_window>` or the `windows` result. `instructions` and `recover` accept only closed windows.

```powershell
& $cli transcript @source --window previous --role user --last 6
& $cli search @source --window '<window-uuid>' 'phrase' --limit 5
```

### Recover a missing detail

Use `transcript "phrase"` to find known chat wording or `search "phrase"` to inspect rollout records. `recover` compares messages and images before the selected boundary with those retained in the recorded replacement history. A historical summary can express an omitted message in different words. Without `--window`, recovery uses the latest boundary written by the selected thread in its active rollout. Use `recover --window previous` to include inherited boundaries in the selection.

Filter missing messages with `--role user` or `--role assistant`. Repeat or omit the option for both. The role filter applies before `candidate_count` and output limits. Images are independent of the message role. Use `--max-images 0` for text only.

```powershell
& $cli recover @source --window previous --role user --max-images 0 --max-messages 4 --max-chars 1200 |
    jq '{
        status, candidate_count, history_ignored_through_rollback, history_ignored_through_gap,
        missing_base_rollouts, damaged_record_count: .damaged_records.count,
        messages: [.messages[] | {rollout, line, role, text, truncated}]
    } | with_entries(select(.value != null))'
```

Check `.status`, candidate counts, and reported boundaries or gaps before reading `.messages`. If the latest boundary was followed by a rollback or gap, select the intended boundary explicitly with `--window N` or inspect the relevant records directly. If the replacement history is unavailable or incomplete, switch to a scoped history read. For malformed records, retry with `--salvage` and check `damaged_record_count`.

Pass a recovered `image_id` to `export-image --id ID --original` for full resolution. For thumbnails, use `recover --export-images` with a positive image limit. Only add `--scale` or `--max-resolution` to `recover` when exporting.

### Estimate current context usage

Run `& $cli context @source` for the selected thread's own usage in the open window. Omit `--window`. Check `window_id` and the latest usage `timestamp` before comparing readings.

`used_tokens` estimates occupancy from the latest recorded response total. `growth_tokens` subtracts the window's first recorded input count (`initial_tokens`) and can be negative. `used_percent` uses the recorded model limit (`context_window`). Missing values are `null`.

The rollout can lag behind live work. Use `get_context_remaining` for your own remaining budget. To estimate growth over a shorter interval, subtract the later reading from the earlier one in the same live window.

### Inspect saved instructions or token counts

`instructions --window N --role developer --limit 5` lists developer messages recorded in the selected window's replacement history. Use `--item N --chars 0:240` to read an excerpt by `.checkpoint_item` in the full replacement history. With `status: ok`, an empty result means no matching text. With `status: no_replacement_history`, use `read --window N --role system --role developer` to inspect earlier records from the same source. The instructions carried into the next window are unknown.

`tokens` and `windows --with-tokens` accumulate model usage across responses. Repeated context can count many times.

`windows --with-tokens` counts each full window, even when time or origin filters select it. Use `tokens` for totals over matching records only.

Use `tokens --by-response` or `tokens --by-summary` for details. Only these modes accept `--limit` and `--cursor`. A summary count comes from the matched response that produced the summary. `null` means unavailable. Reasoning counts describe whole responses, and summary counts can overlap output totals. Use `.totals.total_tokens` for overall usage. If `.responses_with_usage.total_tokens` is smaller than `.response_count`, report the total as partial.
