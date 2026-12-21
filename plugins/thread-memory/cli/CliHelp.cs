using System.Globalization;
using System.Text;

namespace ThreadMemoryCli;

internal static class CliHelp
{
    internal static string Overview(IEnumerable<string> commands)
    {
        var text = new StringBuilder("""
            Usage: Thread-Memory COMMAND [OPTIONS]

            Quick start:
              Resume a checkpoint  Thread-Memory memory overview
              Find topic note IDs  Thread-Memory memory topics
              Read the main note   Thread-Memory memory read --note main
              Read a topic note    Thread-Memory memory read --note ID
              Read several notes   Thread-Memory memory read --note ID --note OTHER_ID
              Estimate usage       Thread-Memory context
              See recent chat      Thread-Memory transcript --last 6
              Find chat text       Thread-Memory transcript "phrase" --role user --last 6
              Search the rollout   Thread-Memory search "phrase" --limit 5
              Expand a search hit  Thread-Memory read --ref REF
              Find a tool call     Thread-Memory search CALL_ID --role tool

            Commands:

            """);
        text.Append('\n');
        foreach (var group in commands.GroupBy(CommandGroup))
        {
            text.Append(group.Key).Append(":\n");
            foreach (string command in group)
                text.Append("  ").Append(command.PadRight(15)).Append(Describe(command).Purpose).Append('\n');
            text.Append('\n');
        }
        return text.Append("""
            Run Thread-Memory COMMAND --help for inputs, output, and an example.
            Use each option once unless its help allows repetition.
            Use --thread UUID (default: CODEX_THREAD_ID). Rollout queries also accept --rollout PATH.
            Rollout queries default to JSON. Memory overview, topics, and read return Markdown.
            Errors go to stderr. Check the CLI exit code before parsing stdout.
            """).ToString();
    }

    private static string CommandGroup(string command) => command switch
    {
        "memory" => "Notes",
        "tool-input" or "tool-output" => "Tool calls",
        "images" or "attachments" or "export-image" or "export-audio" => "Attachments",
        _ => "Chat and history",
    };

    internal static string ForMemory(string? action)
    {
        string usage = action switch
        {
            null => "{overview|topics|read|write|delete}",
            "read" => "read --note ID [--note ID ...]",
            "write" => "write --note ID",
            "delete" => "delete ID",
            _ => action,
        };
        string noteLimit = Program.MaxNoteBytes.ToString("N0", CultureInfo.InvariantCulture);
        var (details, example) = action switch
        {
            "overview" => ("""
                Show the topic directory followed by a blank line and the saved main note.
                If no main note has been saved, only the directory appears.
                If either read fails, keep the other result on stdout, report errors on stderr, and exit 1.
                Use memory read --note ID to open a topic from the directory.
                """, "Thread-Memory memory overview\n         Thread-Memory memory overview --parent"),
            "topics" => ($"""
                List the selected thread's topic IDs and descriptions in a Markdown list on stdout.
                Find relevant topics by description. Open each with Thread-Memory memory read --note ID.
                Notes over {Program.NoteNoticeThresholdKiB} KiB report required compaction on stderr, marked urgent above {Program.NoteUrgentThresholdKiB} KiB.
                Descriptions over {Program.TopicDescriptionNoticeCharacters} characters produce a separate warning.
                A successful listing exits 0.
                An empty directory displays No topic notes. Read the main note with memory read --note main.
                """, "Thread-Memory memory topics\n         Thread-Memory memory topics --parent"),
            "read" => ($"""
                With one --note ID, write the saved UTF-8 Markdown to stdout without adding a newline.
                With --note main alone, a known thread with no main note returns empty stdout and exit code 0.
                Repeat --note ID to read several notes in order, including repeated IDs. In this case
                each successful read starts with ## Note `ID` and a blank line, even when main is empty.
                If any read fails, the CLI keeps other results on stdout, reports errors on stderr, and exits 1.
                Notes over {Program.NoteNoticeThresholdKiB} KiB report required compaction on stderr, marked urgent above {Program.NoteUrgentThresholdKiB} KiB.
                A successful read exits 0.
                Find topic IDs and descriptions with memory topics. An unknown topic ID fails with note_not_found.
                Capture a successful single-topic read as $topicLines. To view only the body,
                use $topicLines | Select-Object -Skip 3. Keep the three-line header when writing.
                """, "Thread-Memory memory read --note main\n         Thread-Memory memory read --note output-layout" +
                    "\n         Thread-Memory memory read --note main --note output-layout" +
                    "\n         Thread-Memory memory read --parent --note ID" +
                    "\n         Thread-Memory memory read --note ID | Select-String '^##[ \\t]+'  # List level-two headings (PowerShell)"),
            "write" => ($"""
                Create or replace the whole note with UTF-8 Markdown from stdin. Blank input fails.
                Use --note main for the main note. To update a topic, read it first and reuse its --note ID.
                Keep the topic header and send the full updated Markdown.
                The note limit is {noteLimit} UTF-8 bytes. An oversized write fails with note_too_large
                and leaves the previous note intact. Condense or split the input and retry.
                A topic starts with three lines:

                  ---
                  description: "Read when setting output filenames or diagnosing misplaced files."
                  ---

                A description must be nonblank and single-line, even after decoding JSON escapes in quotes.
                Use one brief sentence that says when to open the topic.
                The topic header and line endings count toward the limit.
                Topic IDs are 1 to 64 lowercase ASCII letters, digits, or hyphens. Start and end with a letter or digit.
                The ID main selects the main note. A successful write exits 0 and prints a one-line receipt
                to stdout with the note ID and stored size in KiB.
                Topic receipts distinguish creation from update.
                Successful writes over {Program.NoteNoticeThresholdKiB} KiB report required compaction on stderr, marked urgent above {Program.NoteUrgentThresholdKiB} KiB.
                Topic descriptions over {Program.TopicDescriptionNoticeCharacters} characters emit a separate warning on stderr.
                The file examples use PowerShell 7.4 or later to send the existing UTF-8 bytes.
                """, "Get-Content -AsByteStream -Raw .\\main.md | Thread-Memory memory write --note main" +
                    "\n         Get-Content -AsByteStream -Raw .\\topic.md | Thread-Memory memory write --note output-layout"),
            "delete" => ("""
                Archive a topic and remove it from the selected thread's directory and reads.
                Its saved revisions remain available to earlier forks until deleted-thread cleanup.
                An unknown topic ID fails with note_not_found. Writing the same ID creates a new topic.
                """, "Thread-Memory memory delete output-layout"),
            _ => ("""
                overview  Show the topic directory and main note together.
                topics    List the selected thread's other notes (topic notes) with IDs and descriptions.
                read      Read one or more notes in order. Repeat --note ID for more notes.
                write     Create or replace the note selected by --note ID. Oversized input is rejected.
                delete    Archive a topic by ID and remove it from current notes.

                Read and write require --note ID. Use main for the main note, or choose a topic by
                description from memory topics. Open it with memory read --note ID before replacing
                its full Markdown with memory write --note ID using the same ID.
                Run Thread-Memory memory ACTION --help for details.
                """, "Thread-Memory memory overview\n         Thread-Memory memory topics\n         Thread-Memory memory read --note main\n         Thread-Memory memory read --note ID"),
        };
        string noteOption = action is "read" or "write"
            ? "  --note ID          Required. Use main for the main note, or a topic ID.\n" : "";
        string parentOption = action is null or "overview" or "topics" or "read"
            ? "  --parent           As a subagent, read the latest notes of your direct parent.\n" +
              "                     Only for overview, topics, and read. Omit --thread.\n" : "";
        return $"""
            Usage: Thread-Memory memory {usage} [OPTIONS]

            Example: {example}

            {details}

            Options:
            {noteOption}  --thread UUID      Select a thread (default: CODEX_THREAD_ID).
            {parentOption}  --codex-home PATH  Select the Codex home (default: CODEX_HOME or ~/.codex).
              --help, -h         Show this help.

            Use each option once unless listed as repeatable. Errors are plain text on stderr.
            A closed output pipe exits quietly with code 141.
            """;
    }

    internal static string ForCommand(string command, string[] options)
    {
        var (purpose, examples, details) = Describe(command);
        string operands = command switch
        {
            "search" => " PATTERN",
            "transcript" => " [PATTERN]",
            "instructions" => " --window N|UUID|previous",
            "tool-input" or "tool-output" => " (--id ID | --cursor CURSOR)",
            "export-image" or "export-audio" => " --id ID",
            _ => "",
        };
        var text = new StringBuilder($"Usage: Thread-Memory {command}{operands} [OPTIONS]\n\n");
        text.Append(purpose).Append("\n\nExamples:\n");
        foreach (string example in examples)
            text.Append("  Thread-Memory ").Append(command).Append(' ').Append(example).Append('\n');
        text.Append('\n').Append(details).Append('\n');
        var groups = options.ToLookup(option => OptionGroup(command, option));
        foreach (string group in new[] { "Command options", "Scope and filters", "Output and paging", "Source and storage" })
        {
            if (!groups.Contains(group))
                continue;
            text.Append('\n').Append(group).Append(":\n");
            foreach (string option in groups[group])
            {
                var (value, explanation) = DescribeOption(command, option);
                string syntax = value.Length > 0 ? $"{option} {value}" : option;
                text.Append("  ").Append(syntax.PadRight(24)).Append("  ").Append(explanation).Append('\n');
            }
        }
        return text.Append("  --help, -h                Show this help.").ToString();
    }

    private static string OptionGroup(string command, string option) => option switch
    {
        "--thread" or "--rollout" or "--previous" or "--output" or "--salvage" or "--codex-home" => "Source and storage",
        "--since" or "--until" or "--origin" or "--window" or "--segment" or "--turn" or
            "--type" or "--role" or "--tool" or "--phase" or "--item-id" => "Scope and filters",
        "--lines" when command is not ("tool-input" or "tool-output") => "Scope and filters",
        "--limit" or "--cursor" or "--max-chars" or "--budget-chars" or "--format" or "--last" => "Output and paging",
        _ => "Command options",
    };

    private static (string Purpose, string[] Examples, string Details) Describe(string command) => command switch
    {
        "memory" => ("Manage a thread's main note and topic notes.", [], ""),
        "inspect" => ("Summarize rollout segments and recorded window boundaries.", ["--thread UUID"],
            "JSON includes segments and checkpoint_count, the total number of recorded window boundaries. The checkpoints array lists up to five recent boundaries. Use windows for the full list."),
        "lineage" => ("Trace a thread's fork ancestry and rollout sources.", ["--thread UUID"],
            "JSON fork_chain starts with the selected thread. fork_chain_end explains why the walk stopped."),
        "windows" => ("List context windows and their rollout locations.", ["--window current", "--window previous"],
            "Each JSON item has window (number or current) and window_id (UUID or null if unknown).\n" +
            "Time and origin filters select windows. Use tokens to count usage only for matching records."),
        "context" => ("Estimate context usage in the current window.", ["--thread UUID"],
            "used_tokens is the latest recorded response total. It can lag live usage. Missing values are null.\n" +
            "growth_tokens compares it with the first recorded input. used_percent uses the matching turn's context_window.\n" +
            "For cumulative usage across responses, use tokens."),
        "tokens" => ("Report token usage totals or page through usage details.",
            ["--window current", "--window current --by-response --limit 5"],
            "Totals accumulate usage across responses. Repeated context can count multiple times.\n" +
            "Add --by-response or --by-summary for .items and next_cursor.\n" +
            "If responses_with_usage.total_tokens is below response_count, totals.total_tokens covers only part of the recorded usage.\n" +
            "With --cursor, repeat the same scope and the same --by-response or --by-summary mode."),
        "inventory" => ("Count rollout records by type and role.", ["--window current --limit 10"],
            "JSON .items contains grouped counts and example.ref. Use read --ref REF to inspect that record."),
        "search" => ("Find literal text in rollout fields and tool metadata.",
            ["\"phrase\" --limit 5", "CALL_ID --role tool"],
            "Check .items[].text. Open a hit with Thread-Memory read --ref REF using the same source.\n" +
            "Without --cursor, results start at the first match. For recent hits, use --since TIME or --window current.\n" +
            "Tool hits show metadata. Compare .items[].call_id or .items[].item_id exactly.\n" +
            "Pass input_id to tool-input --id or output_id to tool-output --id to open the payload.\n" +
            "For a payload fragment, scope read --tool NAME --metadata-only. If unknown, use --role tool instead.\n" +
            "Context excerpts from --before or --after are in .context[].fields[].text.\n" +
            "For a pattern starting with '-', put options first and place -- before the pattern."),
        "read" => ("Read rollout records, fields, or text slices.",
            ["--item-id ID", "--ref REF", "--ref REF --chars 1200:1600", "--window current --role user --limit 5", "--tool NAME --window current --metadata-only"],
            "By reference: reuse the source. With --ref omit scope, filters, field selectors, --metadata-only, and --cursor.\n" +
            "By scope: choose at most one of --field, --field-index, or --metadata-only.\n" +
            "Text is in .items[].fields[].text. For a slice or field ref, text_truncated describes the selected range.\n" +
            "For the whole field, check that text_offset is 0 and text has text_total_chars Unicode code points.\n" +
            "Use memory read --note ID for notes, and tool-input or tool-output for tool payloads."),
        "tool-input" => ("Read a tool call's arguments by input_id.", ["--id INPUT_ID"],
            "Copy .items[].input_id from search or read and keep the same rollout source.\n" +
            "Find candidates with search RECORDED_ID --role tool, then compare the full call_id or item_id.\n" +
            "JSON text is in .items[].text. Use --pointer for a typed .value."),
        "tool-output" => ("Read a tool call's result by output_id.", ["--id OUTPUT_ID"],
            "Copy .items[].output_id from search or read and keep the same rollout source.\n" +
            "Find candidates with search RECORDED_ID --role tool, then compare the full call_id or item_id.\n" +
            "JSON text is in .items[].text. Use --pointer for a typed .value."),
        "instructions" => ("Read system or developer messages from a window's recorded replacement history.", ["--window 2 --role developer --limit 5"],
            "Find window numbers and UUIDs with windows. JSON .items[].checkpoint_item is the index accepted by --item.\n" +
            "Check .status. With ok, an empty .items array means the selection matched no instruction text.\n" +
            "With no_replacement_history, use read --window N --role system --role developer on the same source.\n" +
            "These records show messages before the boundary. Which instructions carried forward is unknown."),
        "transcript" => ("Read or search recorded user and assistant messages.",
            ["--last 6", "--limit 6", "--limit 6 --cursor CURSOR", "\"phrase\" -i --role user --window previous --last 6"],
            "Optional PATTERN matches literal text in the full message before paging. Matching is case-sensitive by default.\n" +
            "Use --last N for recent messages without a --cursor. For forward pages, use --limit\n" +
            "and pass next_cursor to --cursor with the same pattern and filters.\n" +
            "For a pattern starting with '-', put options first and place -- before the pattern.\n" +
            "JSON .items may include rolled-back turns. To revisit a match in a long message,\n" +
            "use read --ref REF --chars START:END with the item's ref, match_start and match_end."),
        "images" => ("List image metadata and image IDs without exporting files.", ["--window current --limit 5"],
            "JSON has .items and next_cursor. Pass image_id to export-image using the same source."),
        "attachments" => ("List image and audio metadata without exporting files.", ["--media audio --role user --limit 5"],
            "JSON has .items and next_cursor. Items include media, kind, availability, and recorded paths when present.\n" +
            "Pass image_id to export-image or audio attachment_id to export-audio with the same source.\n" +
            "Only one selector can read from stdin."),
        "export-image" => ("Export images selected by image_id.", ["--id ID --max-resolution 512"],
            "JSON .images reports thumbnail_file and any embedded_file. With --original, read original_file.\n" +
            "Check invalid_id_count, unknown_ids, and per-item export_error."),
        "export-audio" => ("Export audio selected by attachment_id.", ["--id ID"],
            "JSON .attachments reports audio_file. Local audio is not copied.\n" +
            "Check invalid_id_count, unknown_ids, and per-item export_error."),
        "recover" => ("Find messages and images omitted from a window's recorded replacement history.", ["--window previous --role user --max-images 0", "--window 2 --export-images --max-resolution 512"],
            "Without --window, use the latest boundary written by the selected thread in its active rollout.\n" +
            "Check JSON status and candidate_count (missing messages after role filtering, before limits).\n" +
            "Image sizing options --scale and --max-resolution require --export-images."),
        _ => throw new InvalidOperationException($"Missing help for {command}."),
    };

    private static (string Value, string Explanation) DescribeOption(string command, string option) => option switch
    {
        "--thread" => ("UUID", "Select a thread. Default: CODEX_THREAD_ID."),
        "--item-id" => ("ID", "Match item_id exactly. Combine with --window or --turn to narrow the scope."),
        "--rollout" => ("PATH", "Use a rollout file. Omit --thread."),
        "--previous" => ("PATH", "Supply a referenced predecessor rollout. Repeat for each file."),
        "--output" => ("NEW_PATH", "Write to a new file and print a JSON receipt."),
        "--salvage" => ("", "Skip damaged records and report their locations."),
        "--codex-home" => ("PATH", "Codex home. Default: CODEX_HOME or ~/.codex."),
        "--since" => ("TIME", command == "windows"
            ? "Match windows overlapping this inclusive lower bound. Use ISO 8601 with a zone."
            : "Inclusive lower bound, ISO 8601 with zone."),
        "--until" => ("TIME", command == "windows"
            ? "Match windows overlapping this exclusive upper bound. Use ISO 8601 with a zone."
            : "Exclusive upper bound, ISO 8601 with zone."),
        "--origin" => ("ORIGIN", "Ownership: all (default), current (own records), inherited, or unknown."),
        "--window" => command switch
        {
            "instructions" or "recover" => ("N|UUID|previous", "Closed windows only. Use previous for the last one, even if inherited."),
            _ => ("N|UUID|previous|current", "Use previous for the last closed window (even if inherited) or current for the open window."),
        },
        "--segment" => ("NAME_OR_ID", "Restrict to one rollout segment."),
        "--lines" => command is "tool-input" or "tool-output"
            ? ("N|START:END", "Page through N payload lines (default: 20) or jump to a 1-based inclusive range.")
            : ("START:END", "Physical JSONL lines per segment (1-based, inclusive)."),
        "--turn" => ("ID", "Restrict to a recorded turn."),
        "--limit" => command switch
        {
            "search" => ("N", "Up to N hits per page in rollout order (default: 20)."),
            "tokens" => ("N", "Page size for --by-response or --by-summary only (default: 20)."),
            _ => ("N", "Return up to N items per page (default: 20)."),
        },
        "--cursor" => command switch
        {
            "tool-input" or "tool-output" => ("CURSOR|-", "Resume next_cursor or read it from stdin. Omit --id, --lines, --pointer, and --budget-chars."),
            "tokens" => ("CURSOR|-", "Resume next_cursor in the same detail mode. Use - for stdin."),
            _ => ("CURSOR|-", "Continue the same query with next_cursor. Use - for stdin."),
        },
        "--max-chars" => command switch
        {
            "recover" => ("N", "Cap total message excerpt characters (default: 2400, 0 for images only)."),
            "transcript" or "instructions" => ("N", "Cap each item excerpt (default: 1000 characters)."),
            "read" => ("N", $"Default: 400 characters, or {HistoryRecords.DefaultReferenceChars} with --ref; capped by --budget-chars."),
            _ => ("N", "Cap each record excerpt (default: 400 characters)."),
        },
        "--budget-chars" => ("N", "Total excerpt characters per page (default: 4000)."),
        "--type" => command == "inventory"
            ? ("TYPE", "Match a kind, raw or projected type, or extension. Repeatable.")
            : ("TYPE", "Match a kind or type. See inventory's example.read_type. Repeatable."),
        "--role" => command switch
        {
            "transcript" => ("ROLE", "Choose user or assistant. Repeat for both."),
            "recover" => ("ROLE", "Filter messages by user or assistant. Repeat for both. Images are unaffected."),
            "instructions" => ("ROLE", "Choose system or developer. Repeat for both."),
            _ => ("ROLE", "user, assistant, system, developer, or tool. Repeatable."),
        },
        "--with-tokens" => ("", "Add token_usage totals for each full window, including records outside the filters."),
        "--by-response" => ("", "Page per-response usage. Omit --by-summary."),
        "--by-summary" => ("", "Page encrypted summary counts and matched output token counts. Omit --by-response."),
        "--tool" => ("NAME", "Match the exact tool name."),
        "--regex" => ("", "Treat PATTERN as a .NET regular expression."),
        "--ignore-case" => ("", "Ignore case (alias: -i). Requires PATTERN."),
        "--before" => ("N", "Context up to N physical lines before a hit in its segment (0 to 20, alias -B)."),
        "--after" => ("N", "Context up to N physical lines after a hit in its segment (0 to 20, alias -A)."),
        "--ref" => command == "read"
            ? ("REF|-", "Reopen a record or field. Use - to read one ref from stdin.")
            : ("REF|-", "Catalog attachments on one record, or read one ref from stdin. Replaces history scope filters."),
        "--metadata-only" => ("", "Show metadata and body_available. Omit --chars."),
        "--field" => ("NAME", "Read a field by name."),
        "--field-index" => ("N", "Read a field by zero-based index."),
        "--chars" => ("START:END", "Zero-based Unicode code points. END is exclusive."),
        "--id" => command switch
        {
            "tool-input" => ("ID|-", "Select one input_id, or read one ID from stdin."),
            "tool-output" => ("ID|-", "Select one output_id, or read one ID from stdin."),
            "export-image" => ("ID|-", "Select an image_id. Repeat --id or pipe one or more IDs, one per line, to --id -."),
            "export-audio" => ("ID|-", "Select an audio attachment_id. Repeat --id or pipe one or more IDs, one per line, to --id -."),
            _ => throw new InvalidOperationException($"Missing ID help for {command}."),
        },
        "--pointer" => ("JSON_POINTER", "Select a typed JSON value. Use '' for the root and omit --lines."),
        "--item" => ("N", "Select the zero-based checkpoint_item index."),
        "--last" => ("N", "Return the last N matches in recorded order, within the budget. Overrides --limit."),
        "--phase" => ("PHASE", "Include only assistant messages in final, commentary, or partial."),
        "--format" => ("FORMAT", "Choose json (default) or markdown."),
        "--media" => ("TYPE", "Choose image or audio. Omit to include both."),
        "--kind" => ("KIND", "Choose inline, local, or reference."),
        "--output-dir" => ("DIR", "Write exported files to this directory (default: temporary directory)."),
        "--original" => ("", "Return the original image file only. Omit --scale and --max-resolution."),
        "--scale" => ("RATIO", command == "recover"
            ? "Set export thumbnail scale, greater than 0 and at most 1 (default: 0.25, or 1 with an explicit cap)."
            : "Set thumbnail scale, greater than 0 and at most 1 (default: 1)."),
        "--max-resolution" => ("PIXELS", $"Cap both thumbnail dimensions (default: {HistoryMedia.DefaultResolution})."),
        "--max-images" => ("N", "Return up to N images (default: 8, 0 for text only)."),
        "--export-images" => ("[DIR]", "Export images to DIR or a temporary folder. Incompatible with --max-images 0."),
        "--max-messages" => ("N", "Return up to N messages (default: 8, 0 for images only)."),
        _ => throw new InvalidOperationException($"Missing help for {option}."),
    };
}
