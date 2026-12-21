#:include legacy-reference.cs
using System.Buffers.Text;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ZstdSharp;

if (args.Length > 1)
{
    Console.Error.WriteLine("Usage: dotnet run --file verify-rollout.cs -- [Thread-Memory.exe]");
    return 2;
}

string cli = Path.GetFullPath(args.FirstOrDefault()
    ?? Environment.GetEnvironmentVariable("THREAD_MEMORY_TEST_CLI_EXE") ?? PackagedCli());
if (!File.Exists(cli))
{
    Console.Error.WriteLine("Thread-Memory.exe was not found. Build the Native AOT CLI or pass its path.");
    return 2;
}

string home = Directory.CreateTempSubdirectory("thread-memory-rollout-").FullName;
string sessions = Directory.CreateDirectory(Path.Combine(home, "sessions")).FullName;
var utf8 = new UTF8Encoding(false, true);

try
{
    SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    await Help();
    Console.WriteLine("Passed command help layout and usage guidance.");
    await OptionValidation();
    Console.WriteLine("Passed rollout option validation.");
    await IndexedHistory();
    Console.WriteLine("Passed scoped history, references, and latest messages after append.");
    await WindowSelectors();
    Console.WriteLine("Passed window UUIDs, previous boundaries, and open window filtering.");
    await ContextUsage();
    Console.WriteLine("Passed current context estimates, turn capacities, and window resets.");
    await InstructionHistory();
    Console.WriteLine("Passed instruction snapshot availability, filtering, and paging.");
    await CompactReferenceGolden();
    Console.WriteLine("Passed the 0.1.87 compact hit reference wire vector.");
    await UnicodeSearch();
    Console.WriteLine("Passed Unicode regex hits and reference round-trips.");
    await TranscriptSearch();
    Console.WriteLine("Passed keyword filtering, excerpts, and paging of chat messages.");
    await NativeItemIds();
    Console.WriteLine("Passed native item IDs, reference round-trips, and scoped exact lookups.");
    await IncrementalIndex();
    Console.WriteLine("Passed incremental context and item lookups, index invalidation, and streaming fallback.");
    await ForkHistory();
    Console.WriteLine("Passed physical fork cutoff, compressed inherited references, and copied subagent provenance.");
    await RetainedSubagentHistory();
    Console.WriteLine("Passed retained parent messages in fresh subagents, including indexed lookups.");
    await LegacyForkRecovery();
    Console.WriteLine("Passed legacy fork recovery and history origin scopes.");
    await DamagedHistory();
    Console.WriteLine("Passed salvage pagination, physical offsets, and UTF-8.");
    await ToolDetails();
    Console.WriteLine("Passed tool metadata privacy, typed JSON values, and line-range reads.");
    await CompactionRecovery();
    Console.WriteLine("Passed recovery of generated images and asynchronous assistant messages.");
    await RealtimeAndMcpRecovery();
    Console.WriteLine("Passed role-aware voice transcript and MCP image recovery.");
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or
    InvalidOperationException or JsonException or KeyNotFoundException or TimeoutException)
{
    Console.Error.WriteLine($"Rollout verification failed. {error.Message}");
    return 1;
}
finally
{
    Directory.Delete(home, recursive: true);
}

async Task Help()
{
    const string expandHit = "read --ref REF";
    string overview = (await HelpText("--help")).ReplaceLineEndings("\n");
    InOrder(overview, "Quick start", "Thread-Memory memory topics\n", "Thread-Memory memory read --note main\n",
        "Thread-Memory memory read --note ID\n",
        "Thread-Memory transcript --last", "Thread-Memory search \"phrase\" --limit", $"Thread-Memory {expandHit}", "Commands:");

    (string Name, string[] Commands)[] groups =
    [
        ("Notes", ["memory"]),
        ("Chat and history", ["transcript", "search", "read", "inspect", "lineage", "windows", "context", "tokens", "inventory",
            "instructions", "recover"]),
        ("Tool calls", ["tool-input", "tool-output"]),
        ("Attachments", ["images", "attachments", "export-image", "export-audio"]),
    ];
    string[] overviewLines = overview.Split('\n').Select(line => line.Trim()).ToArray();
    int previousGroup = Array.IndexOf(overviewLines, "Commands:");
    foreach ((string name, string[] groupCommands) in groups)
    {
        int group = Array.IndexOf(overviewLines, name + ":");
        Require(group > previousGroup, $"Overview should show the '{name}' command group in order.");
        int end = Array.FindIndex(overviewLines, group + 1, line => groups.Any(next => line == next.Name + ":"));
        foreach (string command in groupCommands)
        {
            int entry = Array.FindIndex(overviewLines, line => line.StartsWith(command + " ", StringComparison.Ordinal));
            Require(entry > group && (end == -1 || entry < end), $"Overview should list '{command}' under '{name}'.");
        }
        previousGroup = group;
    }

    string search = await HelpText("search", "--help");
    InOrder(search, "Examples:", "Thread-Memory search \"phrase\" --limit", "--role tool",
        "Scope and filters:", "Output and paging:", "Source and storage:", "--salvage");
    Require(search.Contains(".items[].text", StringComparison.Ordinal) &&
        search.Contains($"Thread-Memory {expandHit}", StringComparison.Ordinal),
        "Search help should show how to inspect and expand a hit.");

    string read = await HelpText("read", "--help");
    InOrder(read, $"Thread-Memory {expandHit}", "Thread-Memory read --window",
        "Thread-Memory read --tool", "Source and storage:", "--salvage");
    Require(read.Contains(".items[].fields[].text", StringComparison.Ordinal),
        "Read help should show where to find the excerpt.");
    DescribesTogether(read, "--max-chars", "400", "1000");
    DescribesTogether(read, "--ref", "--metadata-only");
    DescribesTogether(read, "text_offset", "text_total_chars");

    string transcript = await HelpText("transcript", "--help");
    InOrder(transcript, "Thread-Memory transcript --last", "Thread-Memory transcript --limit",
        "Source and storage:", "--salvage");
    DescribesTogether(transcript, "--last", "--cursor");
    DescribesTogether(transcript, "--phase", "assistant");
    DescribesTogether(transcript, "--ignore-case", "PATTERN");

    string tokens = await HelpText("tokens", "--help");
    InOrder(tokens, "Thread-Memory tokens --window current", "Thread-Memory tokens --window current --by-response",
        "Source and storage:", "--salvage");
    DescribesTogether(tokens, "--cursor", "--by-response", "--by-summary");

    string context = await HelpText("context", "--help");
    InOrder(context, "Thread-Memory context", "Source and storage:", "--thread", "--rollout", "--salvage");

    string inspect = await HelpText("inspect", "--help");
    DescribesTogether(inspect, "segments", "checkpoint_count", "window boundaries", "checkpoints", "five");
    string windows = await HelpText("windows", "--help");
    DescribesTogether(windows, "--window", "closed window", "open window", "current");
    DescribesTogether(windows, "--window", "UUID", "previous");
    string instructions = await HelpText("instructions", "--help");
    DescribesTogether(instructions, "system", "developer", "replacement history");
    DescribesTogether(instructions, "--item", "checkpoint_item");
    DescribesTogether(instructions, "no_replacement_history", "read --window N");
    string recover = await HelpText("recover", "--help");
    DescribesTogether(recover, "messages", "images", "replacement history");
    DescribesTogether(recover, "--window", "latest boundary", "selected thread", "active rollout");
    DescribesTogether(recover, "--role", "user", "assistant");

    async Task<string> HelpText(params string[] arguments)
    {
        var result = await Invoke("", arguments);
        Require(result.Status == 0 && result.Error.Length == 0,
            $"'Thread-Memory {string.Join(' ', arguments)}' should show help without a thread or rollout.");
        return result.Output;
    }

    static void InOrder(string help, params string[] fragments)
    {
        int start = 0;
        foreach (string fragment in fragments)
        {
            int offset = help.IndexOf(fragment, start, StringComparison.Ordinal);
            Require(offset >= 0, $"Help should show '{fragment}' in the expected order.");
            start = offset + fragment.Length;
        }
    }

    static void DescribesTogether(string help, params string[] terms) =>
        Require(help.Split('\n').Any(line => terms.All(term => line.Contains(term, StringComparison.Ordinal))),
            $"Help should explain how {string.Join(", ", terms)} work together.");
}

async Task OptionValidation()
{
    string thread = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, thread), Record(1, "session_meta", new JsonObject { ["id"] = thread }), utf8);
    await ExpectError(thread, ["transcript", "--ignore-case"], "invalid_arguments");
    await ExpectError(thread, ["transcript", "--limit", "1", "--limit=2"], "invalid_arguments");
    await ExpectError(thread, ["search", "needle", "-B", "1", "--before", "2"], "invalid_arguments");
    await ExpectError(thread, ["tokens", "--limit", "1"], "invalid_arguments");
    await ExpectError(thread, ["context", "--window", "current"], "invalid_arguments");
    await ExpectError(thread, ["context", "--turn", "turn-1"], "invalid_arguments");
    foreach (var mode in new[] { "--by-response", "--by-summary" })
        ExpectLines(await Query(thread, ["tokens", mode, "--limit", "1"]));
    await ExpectError(thread, ["recover", "--role", "tool"], "invalid_arguments");
    await ExpectError(thread, ["recover", "--max-resolution", "64"], "invalid_arguments");
    await ExpectError(thread, ["recover", "--scale", "0.5"], "invalid_arguments");
    await ExpectError(thread, ["recover", "--export-images", "--max-images", "0"], "invalid_arguments");
    await Query(thread, ["recover", "--export-images", "--scale", "0.5"]);
}

async Task WindowSelectors()
{
    string thread = Guid.NewGuid().ToString();
    string path = RolloutPath(sessions, thread);
    string first = Guid.NewGuid().ToString();
    string middle = Guid.NewGuid().ToString();
    string current = Guid.NewGuid().ToString();
    File.WriteAllText(path, Record(1, "session_meta", new JsonObject
    {
        ["id"] = thread, ["context_window"] = new JsonObject { ["window_id"] = first },
    }) + Message(2, "needle first"), utf8);
    ExpectLines(await Query(thread, ["search", "needle", "--window", first]), 2);
    ExpectLines(await Query(thread, ["windows", "--window", "previous"]));
    await ExpectError(thread, ["transcript", "--window", "previous"], "invalid_input");

    string earlyFork = Guid.NewGuid().ToString();
    string forkWindow = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, earlyFork), Record(3, "session_meta", new JsonObject
    {
        ["id"] = earlyFork, ["forked_from_id"] = thread, ["history_mode"] = "paginated",
        ["context_window"] = new JsonObject { ["window_id"] = forkWindow },
        ["history_base"] = new JsonObject
        {
            ["thread_id"] = thread, ["end_ordinal_exclusive"] = 3, ["end_byte_offset"] = new FileInfo(path).Length,
        },
    }) + Message(4, "fork reply"), utf8);
    Require(Item(await Query(earlyFork, ["windows", "--window", "current"])).GetProperty("window_id").GetString() == forkWindow,
        "A resumed fork without a compaction must use its own initial window ID.");
    ExpectLines(await Query(earlyFork, ["transcript", "--window", forkWindow]), 2, 2);
    ExpectLines(await Query(earlyFork, ["transcript", "--window", first]), 2, 2);

    File.AppendAllText(path, string.Concat(
        Record(3, "compacted", new JsonObject
        {
            ["window_number"] = 1, ["previous_window_id"] = first, ["window_id"] = middle,
            ["replacement_history"] = new JsonArray(),
        }),
        Message(4, "needle middle"),
        Record(5, "compacted", new JsonObject
        {
            ["window_number"] = 2, ["previous_window_id"] = middle, ["window_id"] = current,
            ["replacement_history"] = new JsonArray(),
        }),
        Message(6, "needle current")), utf8);

    foreach (string[] options in new string[][] { [], ["--salvage"] })
    {
        ExpectLines(await Query(thread, ["search", "needle", "--window", first, .. options]), 2);
        ExpectLines(await Query(thread, ["search", "needle", "--window", middle, .. options]), 4);
        ExpectLines(await Query(thread, ["search", "needle", "--window", "previous", .. options]), 4);
        ExpectLines(await Query(thread, ["transcript", "--window", current, "--last", "2", .. options]), 6);
    }
    var windows = (await Query(thread, ["windows"])).GetProperty("items");
    Require(windows.EnumerateArray().Select(item => item.GetProperty("window_id").GetString())
        .SequenceEqual([first, middle, current]), "The UUIDs did not follow their window intervals.");
    ExpectLines(await Query(thread, ["windows", "--window", "previous"]), 5);
    ExpectLines(await Query(thread, ["windows", "--window", first]), 3);
    Require((await Query(thread, ["recover", "--window", first])).GetProperty("compaction_line").GetInt32() == 3 &&
        (await Query(thread, ["recover", "--window", current])).GetProperty("status").GetString() == "window_not_found",
        "Recovery should only accept the UUID of a closed window.");
    await ExpectError(thread, ["instructions", "--window", current], "invalid_input");

    string fork = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, fork), Record(7, "session_meta", new JsonObject
    {
        ["id"] = fork, ["forked_from_id"] = thread,
        ["context_window"] = new JsonObject { ["window_id"] = first },
        ["history_base"] = new JsonObject
        {
            ["thread_id"] = thread, ["end_ordinal_exclusive"] = 7, ["end_byte_offset"] = new FileInfo(path).Length,
        },
    }), utf8);
    Require(Item(await Query(fork, ["windows", "--window", "current"])).GetProperty("window_id").GetString() == current,
        "A repeated initial window in a new segment must not replace a surviving compaction.");
    ExpectLines(await Query(fork, ["transcript", "--window", first]), 2);
    ExpectLines(await Query(fork, ["transcript", "--window", current]), 6);
    Require((await Query(fork, ["recover"])).GetProperty("status").GetString() == "no_compaction" &&
        (await Query(fork, ["recover", "--window", "previous"])).GetProperty("compaction_line").GetInt32() == 5,
        "Only explicit previous recovery should select an inherited boundary in a fresh fork.");

    string child = Guid.NewGuid().ToString();
    string childWindow = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, child), Record(1, "session_meta", new JsonObject
    {
        ["id"] = child, ["parent_thread_id"] = thread, ["context_window"] = new JsonObject { ["window_id"] = childWindow },
    }) + Record(2, "compacted", new JsonObject
    {
        ["window_number"] = 0, ["window_id"] = childWindow, ["first_window_id"] = childWindow,
    }) + Message(3, "child message"), utf8);
    var initial = Item(await Query(child, ["windows", "--window", "previous"]));
    Require(initial.GetProperty("window").GetInt32() == 0 && initial.GetProperty("window_id").ValueKind == JsonValueKind.Null &&
        (await Query(child, ["recover", "--window", childWindow])).GetProperty("status").GetString() == "window_not_found",
        "A synthetic boundary must not reuse the child's first open window UUID.");
    ExpectLines(await Query(child, ["transcript", "--window", childWindow]), 3);

    string inherited = Guid.NewGuid().ToString();
    string laterWindow = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, inherited), Record(4, "session_meta", new JsonObject
    {
        ["id"] = inherited, ["forked_from_id"] = child,
        ["context_window"] = new JsonObject { ["window_id"] = laterWindow },
        ["history_base"] = new JsonObject
        {
            ["thread_id"] = child, ["end_ordinal_exclusive"] = 4,
            ["end_byte_offset"] = new FileInfo(RolloutPath(sessions, child)).Length,
        },
    }), utf8);
    Require(Item(await Query(inherited, ["windows", "--window", "previous"])).GetProperty("window_id").ValueKind == JsonValueKind.Null &&
        (await Query(inherited, ["recover", "--window", laterWindow])).GetProperty("status").GetString() == "window_not_found",
        "A later fork header must not supply a UUID for the source's synthetic boundary.");
    ExpectLines(await Query(inherited, ["transcript", "--window", childWindow]), 3);
}

async Task ContextUsage()
{
    string thread = Guid.NewGuid().ToString();
    string path = RolloutPath(sessions, thread);
    string first = Guid.NewGuid().ToString();
    string current = Guid.NewGuid().ToString();
    File.WriteAllText(path, Record(1, "session_meta", new JsonObject
    {
        ["id"] = thread, ["context_window"] = new JsonObject { ["window_id"] = first },
    }) + Start(2, "a", 4096) + Usage(3, "a", 100, 125) + Usage(4, "a", 200, 256), utf8);
    JsonElement context = await Query(thread, ["context"]);
    Require(context.GetProperty("estimated").GetBoolean() && context.GetProperty("window_id").GetString() == first &&
        context.GetProperty("initial_tokens").GetInt64() == 100 && context.GetProperty("used_tokens").GetInt64() == 256 &&
        context.GetProperty("growth_tokens").GetInt64() == 156 && context.GetProperty("used_percent").GetDecimal() == 6.25m &&
        (await Query(thread, ["tokens", "--window", "current"])).GetProperty("totals").GetProperty("total_tokens").GetInt64() == 381,
        "Context should use the latest response while tokens still sums both responses.");

    string child = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, child), Record(5, "session_meta", new JsonObject
    {
        ["id"] = child, ["forked_from_id"] = thread, ["history_mode"] = "paginated",
        ["history_base"] = new JsonObject
        {
            ["thread_id"] = thread, ["end_ordinal_exclusive"] = 5, ["end_byte_offset"] = new FileInfo(path).Length,
        },
    }), utf8);
    JsonElement inherited = await Query(child, ["context"]);
    Require(inherited.GetProperty("used_tokens").ValueKind == JsonValueKind.Null &&
        inherited.GetProperty("initial_tokens").ValueKind == JsonValueKind.Null,
        "A fork should not report the parent's responses as its own context usage.");

    File.AppendAllText(path, Start(5, "b", 3072) + Record(6, "compacted", new JsonObject
    {
        ["window_number"] = 1, ["previous_window_id"] = first, ["window_id"] = current,
        ["replacement_history"] = new JsonArray(),
    }), utf8);
    JsonElement reset = await Query(thread, ["context"]);
    Require(reset.GetProperty("window_id").GetString() == current &&
        reset.GetProperty("turn_id").ValueKind == JsonValueKind.Null &&
        reset.GetProperty("timestamp").ValueKind == JsonValueKind.Null &&
        reset.GetProperty("context_window").ValueKind == JsonValueKind.Null &&
        reset.GetProperty("initial_tokens").ValueKind == JsonValueKind.Null &&
        reset.GetProperty("used_tokens").ValueKind == JsonValueKind.Null &&
        reset.GetProperty("growth_tokens").ValueKind == JsonValueKind.Null &&
        reset.GetProperty("used_percent").ValueKind == JsonValueKind.Null,
        "An empty open window should not reuse any token counts from the closed window.");

    File.AppendAllText(path, Usage(7, "b", 800, 900) +
        Start(8, "c", 8192) + Usage(9, "b", 600, 650) + Usage(10, "c", 950, null), utf8);
    JsonElement latest = await Query(child, ["context", "--thread", thread]);
    Require(latest.GetProperty("thread_id").GetString() == thread && latest.GetProperty("turn_id").GetString() == "b" &&
        latest.GetProperty("timestamp").GetString() == Stamp(9) &&
        latest.GetProperty("window_id").GetString() == current && latest.GetProperty("initial_tokens").GetInt64() == 800 &&
        latest.GetProperty("used_tokens").GetInt64() == 650 && latest.GetProperty("growth_tokens").GetInt64() == -150 &&
        latest.GetProperty("context_window").GetInt64() == 3072 && latest.GetProperty("used_percent").GetDecimal() == 21.16m,
        "A delayed response should use its turn's pre-reset capacity and preserve negative growth despite a missing later total.");
    Require(JsonElement.DeepEquals(latest, await Query("", ["context", "--rollout", path])),
        "Explicit thread and rollout selectors should give the same context estimate.");

    File.AppendAllText(path, Checkpoint(11, 2) + Usage(12, "unknown", null, 75), utf8);
    JsonElement partial = await Query(thread, ["context"]);
    Require(partial.GetProperty("window_id").ValueKind == JsonValueKind.Null &&
        partial.GetProperty("used_tokens").GetInt64() == 75 && partial.GetProperty("initial_tokens").ValueKind == JsonValueKind.Null &&
        partial.GetProperty("growth_tokens").ValueKind == JsonValueKind.Null &&
        partial.GetProperty("context_window").ValueKind == JsonValueKind.Null &&
        partial.GetProperty("used_percent").ValueKind == JsonValueKind.Null,
        "Missing input, window ID, or matching turn capacity should leave only the known total.");

    static string Start(int line, string turn, int capacity) => Record(line, "event_msg", new JsonObject
    {
        ["type"] = "task_started", ["turn_id"] = turn, ["model_context_window"] = capacity,
    });

    static string Usage(int line, string turn, int? input, int? total) => Record(line, "token_usage_record", new JsonObject
    {
        ["turn_id"] = turn, ["response_id"] = $"response-{line}",
        ["usage"] = new JsonObject { ["input_tokens"] = input, ["total_tokens"] = total },
    });
}

async Task InstructionHistory()
{
    string thread = Guid.NewGuid().ToString();
    string closed = Guid.NewGuid().ToString();
    JsonObject Instruction(string role, string text) => new()
    {
        ["type"] = "message", ["role"] = role,
        ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text }),
    };
    File.WriteAllText(RolloutPath(sessions, thread), string.Concat(
        Record(1, "session_meta", new JsonObject { ["id"] = thread, ["cwd"] = home }),
        Record(2, "response_item", Instruction("developer", "Before the boundary")),
        Checkpoint(3, 1),
        Record(4, "compacted", new JsonObject { ["window_number"] = 2, ["replacement_history"] = new JsonArray() }),
        Record(5, "compacted", new JsonObject
        {
            ["window_number"] = 3, ["previous_window_id"] = closed,
            ["replacement_history"] = new JsonArray(Instruction("system", "First"), Instruction("system", "Second")),
        })), utf8);

    JsonElement missing = await Query(thread, ["instructions", "--window", "1"]);
    Require(missing.GetProperty("status").GetString() == "no_replacement_history" &&
        missing.GetProperty("items").GetArrayLength() == 0 && missing.GetProperty("next_cursor").ValueKind == JsonValueKind.Null &&
        missing.GetProperty("hint").GetString()!.Contains("read --window 1", StringComparison.Ordinal),
        "A boundary without replacement history should direct the reader to records from that window.");
    ExpectLines(await Query(thread, ["read", "--window", "1", "--role", "system", "--role", "developer"]), 2);

    JsonElement empty = await Query(thread, ["instructions", "--window", "2"]);
    JsonElement filtered = await Query(thread, ["instructions", "--window", "3", "--role", "developer"]);
    foreach (var page in new[] { empty, filtered })
        Require(page.GetProperty("status").GetString() == "ok" && page.GetProperty("items").GetArrayLength() == 0,
            "Available replacement history with no selected messages should report an empty successful page.");

    JsonElement first = await Query(thread, ["instructions", "--window", "3", "--limit", "1"]);
    foreach (var selector in new[] { closed, "previous" })
        ExpectLines(await Query(thread, ["instructions", "--window", selector]), 5, 5);
    string cursor = first.GetProperty("next_cursor").GetString()!;
    JsonElement second = await Query(thread, ["instructions", "--window", "3", "--limit", "1", "--cursor", cursor]);
    Require(Item(first).GetProperty("text").GetString() == "First" && Item(second).GetProperty("text").GetString() == "Second" &&
        second.GetProperty("status").GetString() == "ok" && second.GetProperty("next_cursor").ValueKind == JsonValueKind.Null,
        "The recorded instruction selection should page in replacement history order.");
    await ExpectError(thread, ["instructions", "--window", "1", "--cursor", cursor], "invalid_input");
}

async Task IndexedHistory()
{
    string thread = Guid.NewGuid().ToString();
    string path = RolloutPath(sessions, thread);
    string target = "needle target \u68c0\u7d22 " + new string('x', 1200) + " end of target \U0001f680";
    string[] records =
    [
        Record(1, "session_meta", new JsonObject { ["id"] = thread, ["cwd"] = home }),
        Message(2, "needle before checkpoint"),
        Checkpoint(3, 4),
        Record(4, "event_msg", new JsonObject { ["type"] = "turn_started", ["turn_id"] = "selected-turn" }),
        Message(5, target),
        Checkpoint(6, 9),
        Message(7, "needle in current window"),
    ];
    File.WriteAllText(path, string.Concat(records), utf8);
    JsonElement search = await Query(thread, ["search", "needle", "--window", "9"]);
    ExpectLines(search, 5);
    Require(File.Exists(Path.Combine(home, "state", "plugins", "thread-memory", "rollout-index.sqlite3")),
        "A time- or window-scoped search did not prepare the rollout index.");
    JsonElement hit = Item(search);
    string reference = hit.GetProperty("ref").GetString()!;
    Require(hit.GetProperty("text_truncated").GetBoolean() && hit.GetProperty("text").GetString() == target[..400],
        "Search should return 400 characters by default for the long hit.");
    await ExpectError(thread, ["read", "--ref", reference, "--window", "9"], "invalid_arguments");
    await ExpectError(thread, ["read", "--ref", reference, "--metadata-only"], "invalid_arguments");
    JsonElement record = Item(await Query(thread, ["read", "--lines", "5:5"]));
    Require(record.GetProperty("fields")[0].GetProperty("text").GetString() == target[..400],
        "Read without a reference should still return 400 characters by default.");

    JsonElement timed = await Query(thread, ["search", "needle", "--since", "2026-01-01T08:00:05+08:00",
        "--until", Stamp(7), "--turn", "selected-turn"]);
    ExpectLines(timed, 5);
    JsonElement windows = await Query(thread, ["windows", "--window", "current"]);
    Require(Item(windows).GetProperty("start").GetProperty("line").GetInt64() == 7 &&
        Item(windows).GetProperty("window_id").ValueKind == JsonValueKind.Null &&
        Item(windows).GetProperty("compacted_at").ValueKind == JsonValueKind.Null,
        "The open window did not start after the last compaction.");
    JsonElement previous = Item(await Query(thread, ["windows", "--window", "previous"]));
    Require(previous.GetProperty("window").GetInt32() == 9 && previous.GetProperty("window_id").ValueKind == JsonValueKind.Null,
        "Legacy windows should remain selectable by position without a UUID.");
    JsonElement recent = await Query(thread, ["transcript", "--last", "2", "--limit", "1"]);
    ExpectLines(recent, 5, 7);
    JsonElement message = Item(recent);
    string canonicalPath = message.GetProperty("path").GetString()!;
    string transcriptRef = message.GetProperty("ref").GetString()!;
    string legacyTranscriptRef = LegacyReference.Create(canonicalPath, 5, "transcript", home);
    Require(LegacyReference.IsCompact(transcriptRef, 36), "Transcript did not emit a compact reference.");
    Require(recent.GetProperty("next_cursor").ValueKind == JsonValueKind.Null,
        "Transcript tail mode does not produce a continuation cursor.");
    ExpectLines(await Query(thread, ["transcript", "--phase", "final", "--role", "user"]));
    string cursor = (await Query(thread, ["transcript", "--limit", "1"])).GetProperty("next_cursor").GetString()!;
    ExpectLines(await Query(thread, ["transcript", "--limit", "1", "--cursor", cursor]), 5);
    await ExpectError(thread, ["transcript", "--last", "2", "--cursor", cursor], "invalid_arguments");
    await ExpectError(thread, ["tokens", "--cursor", cursor], "invalid_arguments");

    File.AppendAllText(path, Message(8, "newly appended") + """{"type":""", utf8);
    JsonElement read = Item(await Query(thread, ["read", "--ref", "-"], reference + "\n"));
    Require(read.GetProperty("line").GetInt64() == 5 &&
        read.GetProperty("fields")[0].GetProperty("text").GetString() == target[..1000],
        "A reference from stdin should reopen its record after append with a 1000-character excerpt.");
    JsonElement modernMessage = await Query(thread, ["read", "--ref", transcriptRef]);
    JsonElement legacyMessage = await Query(thread, ["read", "--ref", legacyTranscriptRef]);
    Require(JsonElement.DeepEquals(legacyMessage, modernMessage) &&
        Item(legacyMessage).GetProperty("ref").GetString() == transcriptRef,
        "A legacy transcript reference did not reopen the same message with a compact ref after append.");
    JsonElement tailHit = Item(await Query(thread, ["search", "end of target", "--window", "9"]));
    string tailRef = tailHit.GetProperty("ref").GetString()!;
    string legacyTailRef = LegacyReference.Create(canonicalPath, 5, "hit", home,
        tailHit.GetProperty("field_index").GetInt32(), tailHit.GetProperty("match_start").GetInt32(),
        tailHit.GetProperty("match_end").GetInt32());
    Require(LegacyReference.IsCompact(tailRef, 42), "Search did not emit a compact reference for its hit range.");
    int totalChars = target.EnumerateRunes().Count();
    int tailOffset = totalChars - 1000;
    JsonElement expanded = Item(await Query(thread, ["read", "--ref", tailRef]));
    JsonElement expandedField = expanded.GetProperty("fields")[0];
    Require(expandedField.GetProperty("text_offset").GetInt32() == tailOffset &&
        expandedField.GetProperty("text").GetString() == target[tailOffset..],
        "A reference for a hit near the end should reopen the last 1000 characters.");
    Require(expanded.GetProperty("text_truncated").GetBoolean(),
        "An automatic excerpt that reaches the end but omits the prefix must report truncation.");
    Require(JsonElement.DeepEquals(Item(await Query(thread, ["read", "--ref", legacyTailRef])), expanded),
        "A legacy hit reference did not reopen the same field and match range with a compact ref.");

    JsonElement full = Item(await Query(thread, ["read", "--ref", tailRef, "--max-chars", "1500"]));
    Require(!full.GetProperty("text_truncated").GetBoolean() &&
        full.GetProperty("fields")[0].GetProperty("text").GetString() == target,
        "An explicit --max-chars should override the reference default and return the whole field without truncation.");

    string tailRange = FormattableString.Invariant($"{tailOffset}:{totalChars}");
    JsonElement slice = Item(await Query(thread, ["read", "--ref", tailRef, "--chars", tailRange]));
    Require(!slice.GetProperty("text_truncated").GetBoolean() &&
        slice.GetProperty("fields")[0].GetProperty("text").GetString() == target[tailOffset..],
        "A complete explicit slice must not report truncation just because it omitted the prefix.");
    Require(JsonElement.DeepEquals(Item(await Query(thread,
        ["read", "--ref", legacyTailRef, "--chars", tailRange])), slice),
        "A legacy hit reference did not preserve explicit slice behavior.");
    string fieldRef = Item(await Query(thread, ["read", "--lines", "5:5", "--field-index", "0", "--chars", "0:6"]))
        .GetProperty("ref").GetString()!;
    JsonElement reopenedSlice = Item(await Query(thread, ["read", "--ref", fieldRef]));
    JsonElement reopenedField = reopenedSlice.GetProperty("fields")[0];
    Require(!reopenedSlice.GetProperty("text_truncated").GetBoolean() &&
        reopenedField.GetProperty("text").GetString() == target[..6] &&
        reopenedField.GetProperty("text_offset").GetInt32() == 0 &&
        reopenedField.GetProperty("text_total_chars").GetInt32() == totalChars,
        "A reopened field ref must distinguish a complete slice from complete field coverage.");
    string legacyFieldRef = LegacyReference.Create(canonicalPath, 5, "field", home, 0, 0, 6);
    Require(JsonElement.DeepEquals(Item(await Query(thread, ["read", "--ref", legacyFieldRef])), reopenedSlice),
        "A legacy field reference did not preserve its saved character slice.");
    JsonElement clipped = Item(await Query(thread, ["read", "--ref", tailRef, "--chars", tailRange, "--budget-chars", "999"]));
    Require(clipped.GetProperty("text_truncated").GetBoolean() &&
        clipped.GetProperty("fields")[0].GetProperty("text").GetString() == target[tailOffset..^2],
        "An explicit slice larger than the page budget must report truncation.");
    ExpectLines(await Query(thread, ["transcript", "--window", "current", "--last", "2"]), 7, 8);

    string firstMessage = records[1];
    records[1] = firstMessage.Insert(firstMessage.Length - 1, " ");
    File.WriteAllText(path, string.Concat(records), utf8);
    await ExpectError(thread, ["read", "--ref", tailRef], "invalid_input");
    await ExpectError(thread, ["read", "--ref", legacyTailRef], "invalid_input");

    records[1] = firstMessage;
    records[4] = Message(5, "rewritten");
    File.WriteAllText(path, string.Concat(records), utf8);
    await ExpectError(thread, ["read", "--ref", reference], "invalid_input");
    await ExpectError(thread, ["read", "--ref", legacyTailRef], "invalid_input");
}

async Task CompactReferenceGolden()
{
    const string thread = "00000000-0000-4000-8000-000000000087";
    const string text = "before wire marker; after";
    const string header = """{"timestamp":"2026-01-01T00:00:01Z","ordinal":1,"type":"session_meta","payload":{"id":"00000000-0000-4000-8000-000000000087"}}""";
    const string message = """{"timestamp":"2026-01-01T00:00:02Z","ordinal":2,"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"before wire marker; after"}]}}""";
    File.WriteAllText(RolloutPath(sessions, thread), header + "\n" + message + "\n", utf8);

    JsonElement hit = Item(await Query(thread, ["search", "wire marker"]));
    string canonicalPath = hit.GetProperty("path").GetString()!;
    // Captured from the packaged 0.1.87 CLI. Only the temp path's 8-byte segment ID is variable.
    const string capturedRef = "r2_MoDD2KVH67kjZNy8VqdHxSQE9S6SAgAHCw";
    byte[] wire = Base64Url.DecodeFromChars(capturedRef.AsSpan(3));
    SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPath.ToLowerInvariant())).AsSpan(0, 8).CopyTo(wire.AsSpan(1, 8));
    string expectedRef = "r2_" + Base64Url.EncodeToString(wire);

    JsonElement reopened = Item(await Query(thread, ["read", "--ref", expectedRef]));
    Require(hit.GetProperty("ref").GetString() == expectedRef && reopened.GetProperty("ref").GetString() == expectedRef &&
        reopened.GetProperty("line").GetInt32() == 2 && reopened.GetProperty("match_start").GetInt32() == 7 &&
        reopened.GetProperty("match_end").GetInt32() == 18 && reopened.GetProperty("fields")[0].GetProperty("text").GetString() == text,
        "The 0.1.87 compact hit reference must still reopen the same field and range and be emitted byte-for-byte.");
}

async Task UnicodeSearch()
{
    const string glyph = "\U00020bb7";
    string thread = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, thread),
        Record(1, "session_meta", new JsonObject { ["id"] = thread }) + Message(2, $"A{glyph}Z"), utf8);

    string? reference = null;
    foreach (string pattern in new[] { ".(?=Z$)", "(?<=A).", $"{glyph}(?=Z$)" })
    {
        JsonElement hit = Item(await Query(thread, ["search", "--regex", pattern, "--max-chars", "1"]));
        Require(hit.GetProperty("match_start").GetInt32() == 1 && hit.GetProperty("match_end").GetInt32() == 2 &&
            hit.GetProperty("text_offset").GetInt32() == 1 && hit.GetProperty("text").GetString() == glyph,
            $"A non-empty regex match for '{pattern}' must cover the complete Unicode character.");
        string hitRef = hit.GetProperty("ref").GetString()!;
        reference ??= hitRef;
        Require(hitRef == reference, "Regex matches covering the same Unicode range should produce the same reference.");
    }

    JsonElement reopened = Item(await Query(thread, ["read", "--ref", reference!, "--max-chars", "1"]));
    Require(reopened.GetProperty("match_start").GetInt32() == 1 && reopened.GetProperty("match_end").GetInt32() == 2 &&
        reopened.GetProperty("fields")[0].GetProperty("text").GetString() == glyph,
        "A regex hit reference should reopen the complete Unicode character at the same range.");

    foreach (string pattern in new[] { "(?=Z$)", @"(?=\uDFB7)" })
    {
        JsonElement empty = Item(await Query(thread, ["search", "--regex", pattern, "--max-chars", "1"]));
        Require(empty.GetProperty("match_start").GetInt32() == 2 && empty.GetProperty("match_end").GetInt32() == 2,
            $"A zero-width regex hit for '{pattern}' must preserve its empty range.");
    }
}

async Task TranscriptSearch()
{
    const string keyword = "Need.le\U0001f680";
    const int previewLimit = 12;
    string prefix = "\U0001f9ea" + new string('x', 1200) + " ";
    string body = $"{prefix}{keyword} followed by another {keyword}";
    string thread = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, thread),
        Record(1, "session_meta", new JsonObject { ["id"] = thread, ["cwd"] = home }) +
        Message(2, new string('x', 1200)) +
        Message(3, body) +
        Record(4, "event_msg", new JsonObject
        {
            ["type"] = "item_completed", ["item"] = new JsonObject
            {
                ["type"] = "UserMessage", ["id"] = "different-from-response-item",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "Text", ["text"] = body }),
            },
        }) +
        Message(5, "NeedXle\U0001f680 and need.le\U0001f680") +
        Message(6, body) +
        Record(7, "event_msg", new JsonObject { ["type"] = "user_message", ["message"] = $"Legacy {keyword}" }) +
        Message(8, $"# AGENTS.md instructions\n\nHidden {keyword}") +
        Message(9, new string('x', 1200)), utf8);

    string[] filter = ["transcript", keyword, "--role", "user", "--max-chars", previewLimit.ToString()];
    JsonElement streaming = await Query(thread, filter);
    ExpectLines(streaming, 3, 6);
    JsonElement insensitive = await Query(thread, [.. filter, "-i"]);
    ExpectLines(insensitive, 3, 5, 6);
    Require(Item(insensitive, 1).GetProperty("match_start").GetInt32() == 13 &&
        Item(insensitive, 1).GetProperty("text").GetString()!.Contains(keyword.ToLowerInvariant(), StringComparison.Ordinal),
        "Case-insensitive transcript matching should preserve literal punctuation, original text, and Unicode offsets.");
    JsonElement match = Item(streaming);
    int matchStart = prefix.EnumerateRunes().Count();
    int matchEnd = matchStart + keyword.EnumerateRunes().Count();
    int offset = match.GetProperty("text_offset").GetInt32();
    string excerpt = match.GetProperty("text").GetString()!;
    Require(match.GetProperty("match_start").GetInt32() == matchStart &&
        match.GetProperty("match_end").GetInt32() == matchEnd && offset > 0 &&
        offset <= matchStart && matchEnd <= offset + previewLimit &&
        excerpt.EnumerateRunes().SequenceEqual(body.EnumerateRunes().Skip(offset).Take(previewLimit)) &&
        excerpt.Contains(keyword, StringComparison.Ordinal) &&
        match.GetProperty("omitted_chars").GetInt32() == body.EnumerateRunes().Count() - previewLimit,
        "The excerpt should include the first literal hit and count Unicode code points from the full visible message.");

    string reference = match.GetProperty("ref").GetString()!;
    Require(Item(streaming, 1).GetProperty("ref").GetString() != reference,
        "Separate chat messages with identical bodies must retain different references.");
    JsonElement reopened = Item(await Query(thread, ["read", "--ref", reference, "--max-chars", "2000"]));
    Require(reopened.GetProperty("fields")[0].GetProperty("text").GetString() == body,
        "A keyword hit reference should reopen the original message.");
    JsonElement unfiltered = Item(await Query(thread, ["transcript", "--limit", "2", "--max-chars", "12"]), 1);
    Require(unfiltered.GetProperty("ref").GetString() == reference && !unfiltered.TryGetProperty("match_start", out _) &&
        !unfiltered.TryGetProperty("match_end", out _) && !unfiltered.TryGetProperty("text_offset", out _) &&
        unfiltered.GetProperty("text").GetString() == string.Concat(body.EnumerateRunes().Take(previewLimit)),
        "Unfiltered transcripts should still show the prefix and use the existing JSON shape and reference.");

    JsonElement first = await Query(thread, [.. filter, "--limit", "1"]);
    ExpectLines(first, 3);
    JsonElement second = await Query(thread, [.. filter, "--limit", "1", "--cursor", first.GetProperty("next_cursor").GetString()!]);
    ExpectLines(second, 6);
    Require(second.GetProperty("next_cursor").ValueKind == JsonValueKind.Null,
        "Nonmatching records and event mirrors should not create a continuation page.");
    ExpectLines(await Query(thread, [.. filter, "--budget-chars", "12"]), 3);

    ExpectLines(await Query(thread, ["search", keyword, "--role", "user", "--since", Stamp(1)]), 3, 4, 6, 7, 8);
    JsonElement indexed = await Query(thread, [.. filter, "--since", Stamp(1)]);
    JsonElement indexedTail = await Query(thread, [.. filter, "--last", "2"]);
    JsonElement streamedTail = await Query(thread, [.. filter, "--last", "2", "--salvage"]);
    Require(JsonElement.DeepEquals(streaming, indexed) && JsonElement.DeepEquals(streaming, indexedTail) &&
        JsonElement.DeepEquals(streaming, streamedTail),
        "Streaming, indexed, and tail queries should agree on the matching messages and their excerpts.");
    ExpectLines(await Query(thread, [.. filter, "--last", "1"]), 6);
    ExpectLines(await Query(thread, [.. filter, "--ignore-case", "--last", "2"]), 5, 6);
}

async Task NativeItemIds()
{
    const string id = "msg_Ab12";
    string thread = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, thread),
        Record(1, "session_meta", new JsonObject { ["id"] = thread }) +
        Checkpoint(2, 1) +
        IdentifiedMessage(3, id, "native message") +
        IdentifiedMessage(4, id + "3", "longer ID") +
        IdentifiedMessage(5, id.ToLowerInvariant(), "different case") +
        Message(6, "message without ID"), utf8);

    string[][] queries = [["transcript"], ["search", "message"], ["read", "--lines", "3:6"]];
    foreach (string[] query in queries)
    {
        JsonElement page = await Query(thread, query);
        JsonElement message = Item(page);
        string reference = message.GetProperty("ref").GetString()!;
        Require(message.GetProperty("item_id").GetString() == id && reference != id &&
            Item(await Query(thread, ["read", "--ref", reference])).GetProperty("item_id").GetString() == id,
            $"{query[0]} should retain the recorded message ID alongside its reusable ref.");
        JsonElement missing = page.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("line").GetInt32() == 6);
        Require(!missing.TryGetProperty("item_id", out var value) || value.ValueKind == JsonValueKind.Null,
            $"{query[0]} should not invent an item ID for a message without one.");
    }

    string[] lookup = ["read", "--item-id", id];
    JsonElement exact = await Query(thread, lookup);
    ExpectLines(exact, 3);
    Require(Item(exact).GetProperty("fields")[0].GetProperty("text").GetString() == "native message",
        "An exact item ID should reopen the matching message body.");
    ExpectLines(await Query(thread, ["read", "--item-id", "msg_unknown"]));
    ExpectLines(await Query(thread, [.. lookup, "--window", "current", "--turn", "turn-a"]), 3);
    ExpectLines(await Query(thread, [.. lookup, "--window", "previous"]));
    ExpectLines(await Query(thread, [.. lookup, "--turn", "turn-b"]));

    static string IdentifiedMessage(int line, string itemId, string text) => Record(line, "response_item", new JsonObject
    {
        ["type"] = "message", ["id"] = itemId, ["role"] = "user", ["turn_id"] = "turn-a",
        ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text }),
    });
}

async Task IncrementalIndex()
{
    string thread = Guid.NewGuid().ToString();
    string path = RolloutPath(sessions, thread);
    string header = Record(1, "session_meta", new JsonObject { ["id"] = thread });
    const string id = "msg_repeat";
    string[] read = ["read", "--item-id", id];
    string Chat(int line, string itemId) => Record(line, "response_item", new JsonObject
    {
        ["type"] = "message", ["role"] = "user", ["id"] = itemId,
        ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = $"message {line}" }),
    });
    string Usage(int line, int total) => Record(line, "token_usage_record", new JsonObject
    {
        ["turn_id"] = "a", ["response_id"] = $"r-{line}",
        ["usage"] = new JsonObject { ["input_tokens"] = total - 5, ["total_tokens"] = total },
    });
    File.WriteAllText(path, header + Chat(2, id) + Usage(3, 300), utf8);
    JsonElement first = await Query(thread, ["context"]);
    Require(first.GetProperty("used_tokens").GetInt64() == 300, "Missing cold context sample.");
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(home, "state", "plugins", "thread-memory", "rollout-index.sqlite3"),
        Pooling = false, Mode = SqliteOpenMode.ReadWrite,
    }.ToString());
    db.Open();
    using var command = db.CreateCommand();
    command.Parameters.AddWithValue("$owner", thread);
    long Number(string sql)
    {
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }
    const string Used = "SELECT used_tokens FROM context_usage WHERE rollout IN (SELECT id FROM rollout_files WHERE owner_thread_id=$owner)";
    const string Hits = "SELECT count(*) FROM record_locations WHERE item_id='msg_repeat' AND rollout IN (SELECT id FROM rollout_files WHERE owner_thread_id=$owner)";
    Require(Number(Used) == 300 && Number(Hits) == 1, "Context must also populate the ID index.");

    File.AppendAllText(path, Checkpoint(4, 1) + Chat(5, id) + Usage(6, 91) + Chat(7, "消息-7"), utf8);
    ExpectLines(await Query(thread, [.. read, "--window", "current"]), 5);
    ExpectLines(await Query(thread, [.. read, "--window", "previous"]), 2);
    ExpectLines(await Query(thread, ["read", "--item-id", "消息-7"]), 7);
    Require(Number(Used) == 91 && Number(Hits) == 2, "ID lookup must refresh context after append.");
    var page = await Query(thread, [.. read, "--limit", "1"]);
    ExpectLines(page, 2);
    ExpectLines(await Query(thread, [.. read, "--limit", "1", "--cursor", page.GetProperty("next_cursor").GetString()!]), 5);
    foreach (var query in new string[][] { read, ["context"] })
        Require(JsonElement.DeepEquals(await Query(thread, query), await Query(thread, [.. query, "--salvage"])),
            "An indexed result differs from streaming.");

    File.WriteAllText(path, header + Chat(2, "msg_other") + Usage(3, 207), utf8);
    ExpectLines(await Query(thread, read));
    Require(Number(Used) == 207 && Number(Hits) == 0, "Truncation left stale context or IDs.");
    File.WriteAllText(path, header + Chat(2, "msg_fresh") + Usage(3, 208), utf8);
    ExpectLines(await Query(thread, ["read", "--item-id", "msg_fresh"]), 2);
    Require(Number(Used) == 208, "Same-size rewrite left stale usage.");
    string tail = Usage(4, 412);
    File.AppendAllText(path, tail[..^4], utf8);
    Require((await Query(thread, ["context"])).GetProperty("used_tokens").GetInt64() == 208,
        "An incomplete final line should use the last valid reading.");
    File.AppendAllText(path, tail[^4..], utf8);
    Require((await Query(thread, ["context"])).GetProperty("used_tokens").GetInt64() == 412 &&
        Number(Used) == 412, "A finished append did not update the cached reading.");

    File.AppendAllText(path,
        Record(5, "event_msg", new JsonObject { ["type"] = "exec_command_begin", ["id"] = "exec-1" }) +
        Record(6, "event_msg", new JsonObject { ["type"] = "item_completed",
            ["item"] = new JsonObject { ["type"] = "CommandExecution", ["id"] = "exec-1" } }) +
        Record(7, "event_msg", new JsonObject { ["type"] = "task_started", ["id"] = "exec-1" }) +
        Record(8, "response_item", new JsonObject { ["type"] = "function_call", ["id"] = "invalid label" }), utf8);
    string[] tools = ["read", "--item-id", "exec-1", "--metadata-only"];
    ExpectLines(await Query(thread, tools), 5, 6);
    ExpectLines(await Query(thread, ["read", "--item-id", "invalid label"]));
    Require(JsonElement.DeepEquals(await Query(thread, tools), await Query(thread, [.. tools, "--salvage"])),
        "Tool and event IDs should have the same visibility with and without the index.");

    // A busy writer must not leave readers stuck on an obsolete snapshot.
    command.CommandText = "BEGIN IMMEDIATE";
    command.ExecuteNonQuery();
    try
    {
        File.AppendAllText(path, Chat(9, id) + Usage(10, 503), utf8);
        ExpectLines(await Query(thread, read), 9);
        Require((await Query(thread, ["context"])).GetProperty("used_tokens").GetInt64() == 503 &&
            Number(Used) == 412, "A blocked refresh must fall back to streaming the appended data.");
    }
    finally
    {
        command.CommandText = "ROLLBACK";
        command.ExecuteNonQuery();
    }
    await Query(thread, ["context"]);
    Require(Number(Used) == 503 && Number(Hits) == 1, "Refresh should resume after the lock is released.");

    // A resumed thread pins a prefix of an earlier file. The suffix stays visible
    // to explicit queries of the full file, but must not leak into the new segment.
    string owner = Guid.NewGuid().ToString();
    string prior = RolloutPath(sessions, owner);
    string prefix = Record(1, "session_meta", new JsonObject { ["id"] = owner }) +
        Record(2, "event_msg", new JsonObject { ["type"] = "task_started", ["turn_id"] = "a", ["model_context_window"] = 5000 }) +
        Chat(3, id) + Usage(4, 90);
    File.WriteAllText(prior, prefix + Chat(5, id) + Usage(6, 900), utf8);
    ExpectLines(await Query(owner, read), 3, 5);
    string current = Path.Combine(sessions, $"rollout-2026-01-02T00-00-00-{owner}_{Guid.NewGuid():D}.jsonl");
    File.WriteAllText(current, Record(5, "session_meta", new JsonObject
    {
        ["id"] = owner, ["history_base"] = new JsonObject
        {
            ["thread_id"] = owner, ["end_ordinal_exclusive"] = 5, ["end_byte_offset"] = utf8.GetByteCount(prefix)
        },
    }) + Chat(6, id), utf8);
    ExpectLines(await Query(owner, read), 3, 2);
    Require((await Query(owner, ["context"])).GetProperty("used_tokens").GetInt64() == 90,
        "A segment with no usage inherited a total after the cutoff.");
    File.AppendAllText(current, Usage(7, 145), utf8);
    var continued = await Query(owner, ["context"]);
    Require(continued.GetProperty("growth_tokens").GetInt64() == 60 &&
        continued.GetProperty("context_window").GetInt64() == 5000, "Lost an earlier segment's baseline or capacity.");
    File.AppendAllText(current, Checkpoint(8, 1) + Usage(9, 42), utf8);
    foreach (var query in new string[][] { read, ["context"] })
        Require(JsonElement.DeepEquals(await Query(owner, query), await Query(owner, [.. query, "--salvage"])),
            "Resumed thread queries must match streaming after a reset.");
    command.Parameters["$owner"].Value = owner;
    Require(Number(Hits) == 4, "Expected the full file, pinned prefix, and resumed file to have separate indexes.");
    ExpectLines(await Query("", [.. read, "--rollout", prior]), 3, 5);

    // A fork can reuse its parent's window boundary without inheriting counters or turn capacity.
    string parent = Guid.NewGuid().ToString(), fork = Guid.NewGuid().ToString(), window = Guid.NewGuid().ToString();
    string shared = Record(1, "session_meta", new JsonObject { ["id"] = parent }) +
        Record(2, "event_msg", new JsonObject { ["type"] = "task_started", ["turn_id"] = "a", ["model_context_window"] = 5000 }) +
        Record(3, "compacted", new JsonObject { ["window_number"] = 1, ["window_id"] = window }) + Usage(4, 700);
    File.WriteAllText(RolloutPath(sessions, parent), shared + Checkpoint(5, 2), utf8);
    File.WriteAllText(RolloutPath(sessions, fork), Record(5, "session_meta", new JsonObject
    {
        ["id"] = fork, ["forked_from_id"] = parent, ["history_base"] = new JsonObject
        {
            ["thread_id"] = parent, ["end_ordinal_exclusive"] = 5, ["end_byte_offset"] = utf8.GetByteCount(shared)
        },
    }) + Usage(6, 50), utf8);
    var estimate = await Query(fork, ["context"]);
    Require(estimate.GetProperty("window_id").GetString() == window &&
        estimate.GetProperty("growth_tokens").GetInt64() == 5 &&
        estimate.GetProperty("context_window").ValueKind == JsonValueKind.Null &&
        JsonElement.DeepEquals(estimate, await Query(fork, ["context", "--salvage"])),
        "Indexed fork usage must match streaming without borrowing the parent's turn.");
    command.Parameters["$owner"].Value = parent;
    Require(Number(Used) == 700, "The pinned prefix must be indexed as its owner.");
    command.Parameters["$owner"].Value = fork;
    Require(Number(Used) == 50, "The fork must index its own usage separately.");
}

async Task ForkHistory()
{
    string parent = Guid.NewGuid().ToString();
    string child = Guid.NewGuid().ToString();
    string archive = Directory.CreateDirectory(Path.Combine(home, "archived_sessions")).FullName;
    string parentPath = RolloutPath(archive, parent);
    string parentPrefix = Record(1, "session_meta", new JsonObject { ["id"] = parent }) + Message(2, "before fork");
    File.WriteAllText(parentPath, parentPrefix + Message(3, "parent updated later"), utf8);
    File.WriteAllText(RolloutPath(sessions, child), Record(3, "session_meta", new JsonObject
    {
        ["id"] = child,
        ["forked_from_id"] = parent,
        ["history_base"] = new JsonObject
        {
            ["thread_id"] = parent,
            ["end_ordinal_exclusive"] = 3,
            ["end_byte_offset"] = utf8.GetByteCount(parentPrefix),
        },
    }) + Message(4, "owned by fork"), utf8);

    JsonElement fork = await Query(child, ["transcript"]);
    ExpectLines(fork, 2, 2);
    var inherited = Item(fork);
    Require(inherited.GetProperty("text").GetString() == "before fork" &&
        inherited.GetProperty("thread_id").GetString() == parent &&
        inherited.GetProperty("origin").GetString() == "inherited" &&
        Item(fork, 1).GetProperty("origin").GetString() == "current",
        "Fork transcript included the wrong history or provenance.");
    ExpectLines(await Query(child, ["transcript", "--origin", "current"]), 2);

    string subagent = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, subagent), Record(1, "session_meta", new JsonObject
    {
        ["id"] = subagent,
        ["forked_from_id"] = parent,
        ["parent_thread_id"] = child,
        ["subagent_history_start_ordinal"] = 3,
    }) + Message(2, "copied to subagent") + Message(3, "owned by subagent"), utf8);
    JsonElement copied = await Query(subagent, ["transcript", "--origin", "inherited"]);
    ExpectLines(copied, 2);
    Require(Item(copied).GetProperty("forked_from_thread_id").GetString() == parent &&
        Item(copied).GetProperty("timestamp_origin").GetString() == "copied_at",
        "The copied message did not identify its original thread and copied timestamp.");

    string canonicalParentPath = inherited.GetProperty("path").GetString()!;
    string inheritedRef = inherited.GetProperty("ref").GetString()!;
    string legacyInheritedRef = LegacyReference.Create(canonicalParentPath, 2, "transcript");
    JsonElement later = Item(await Query(parent, ["transcript", "--last", "1"]));
    string laterRef = later.GetProperty("ref").GetString()!;
    string legacyLaterRef = LegacyReference.Create(canonicalParentPath, 3, "transcript");

    using (var compressor = new Compressor())
        File.WriteAllBytes(parentPath + ".zst", compressor.Wrap(File.ReadAllBytes(parentPath)).ToArray());
    File.Delete(parentPath);

    foreach (string reference in new[] { inheritedRef, legacyInheritedRef })
    {
        JsonElement reopened = Item(await Query(child, ["read", "--ref", reference]));
        Require(reopened.GetProperty("ref").GetString() == inheritedRef &&
            reopened.GetProperty("origin").GetString() == "inherited" &&
            reopened.GetProperty("thread_id").GetString() == parent &&
            reopened.GetProperty("path").GetString() == canonicalParentPath + ".zst" &&
            reopened.GetProperty("fields")[0].GetProperty("text").GetString() == "before fork",
            "An inherited reference must reopen the same parent message after same-path compression.");
    }
    foreach (string reference in new[] { laterRef, legacyLaterRef })
    {
        await ExpectError(child, ["read", "--ref", reference], "invalid_input");
        JsonElement reopened = Item(await Query(parent, ["read", "--ref", reference]));
        Require(reopened.GetProperty("ref").GetString() == laterRef && reopened.GetProperty("line").GetInt32() == 3 &&
            reopened.GetProperty("fields")[0].GetProperty("text").GetString() == "parent updated later",
            "A reference beyond the fork cutoff must remain readable in the compressed parent source.");
    }
}

async Task RetainedSubagentHistory()
{
    string parent = Guid.NewGuid().ToString();
    string child = Guid.NewGuid().ToString();
    var copy = JsonNode.Parse(Message(3, "shared phrase from parent"))!;
    copy["payload"]!["content"]!.AsArray().Insert(1, new JsonObject
    {
        ["type"] = "input_image", ["image_url"] = "parent.png",
    });
    copy["metadata"] = new JsonObject
    {
        ["inherited_user_message"] = true,
        ["retain_across_windows"] = true,
        ["retained_source"] = new JsonObject
        {
            ["id"] = new JsonObject { ["role"] = "user", ["turn_id"] = "parent-turn", ["message_id"] = "parent-message" },
            ["revision"] = "r1", ["complete"] = true,
        },
    };
    File.WriteAllText(RolloutPath(sessions, child), Record(1, "session_meta", new JsonObject
    {
        ["id"] = child, ["cwd"] = home,
        ["source"] = new JsonObject
        {
            ["subagent"] = new JsonObject { ["thread_spawn"] = new JsonObject { ["parent_thread_id"] = parent } },
        },
    }) + Record(2, "event_msg", new JsonObject { ["type"] = "turn_started", ["turn_id"] = "child-turn" })
        + copy.ToJsonString() + "\n" + Message(4, "shared phrase from child"), utf8);

    foreach (string[] scope in new string[][] { [], ["--since", Stamp(1)] })
    {
        JsonElement inherited = await Query(child, ["search", "shared phrase", "--origin", "inherited", .. scope]);
        ExpectLines(inherited, 3);
        JsonElement transcript = await Query(child, ["transcript", "--origin", "inherited", .. scope]);
        ExpectLines(transcript, 3);
        JsonElement reopened = await Query(child, ["read", "--ref", Item(transcript).GetProperty("ref").GetString()!]);
        string oldRef = LegacyReference.Create(Item(inherited).GetProperty("path").GetString()!, 3, "record", home);
        JsonElement saved = await Query(child, ["read", "--ref", oldRef]);
        JsonElement image = Item(await Query(child, ["attachments", "--ref", oldRef]));
        Require(image.GetProperty("path").GetString() == "parent.png" && !image.TryGetProperty("resolved_path", out _),
            "A saved ref must reach the retained attachment without resolving its relative path in the child thread.");
        foreach (var result in new[] { Item(inherited), Item(transcript), Item(reopened), Item(saved) })
        {
            Require(result.GetProperty("thread_id").GetString() == child && result.GetProperty("origin").GetString() == "inherited"
                && result.GetProperty("copied_from_thread_id").GetString() == parent && !result.TryGetProperty("forked_from_thread_id", out _)
                && result.GetProperty("timestamp_origin").GetString() == "copied_at" && result.GetProperty("turn_id").GetString() == "parent-turn",
                "A retained parent message lost its source or was attributed to the child's turn.");
        }
        ExpectLines(await Query(child, ["search", "shared phrase", "--origin", "current", .. scope]), 4);
        JsonElement current = await Query(child, ["transcript", "--origin", "current", .. scope]);
        ExpectLines(current, 4);
        Require(Item(current).GetProperty("turn_id").GetString() == "child-turn", "A retained copy interrupted the child's turn.");
    }
}

async Task LegacyForkRecovery()
{
    string parent = Guid.NewGuid().ToString();
    string child = Guid.NewGuid().ToString();
    JsonNode copy = JsonNode.Parse(Message(2, "marked as copied"))!;
    copy["metadata"] = new JsonObject { ["inherited_user_message"] = true };
    string path = RolloutPath(sessions, child);
    File.WriteAllText(path, Record(1, "session_meta", new JsonObject
    {
        ["id"] = child, ["forked_from_id"] = parent, ["cwd"] = home,
    }) + copy.ToJsonString() + "\n" +
        Settings(3, parent) +
        Record(4, "event_msg", new JsonObject { ["type"] = "turn_started", ["turn_id"] = "parent-turn" }) +
        Message(5, "ambiguous prefix") +
        Checkpoint(6, 4) +
        Settings(7, child) +
        Message(8, "owned message before compaction") +
        Record(9, "compacted", new JsonObject { ["window_number"] = 5, ["replacement_history"] = new JsonArray() }),
        utf8);

    JsonElement recovery = await Query(child, ["recover"]);
    var messages = recovery.GetProperty("messages");
    Require(recovery.GetProperty("status").GetString() == "ok" &&
        recovery.GetProperty("compaction_line").GetInt32() == 9 &&
        messages.GetArrayLength() == 1 && messages[0].GetProperty("line").GetInt32() == 8,
        "Recovery did not select the legacy fork's own compaction and its missing message.");
    JsonElement owned = await Query(child, ["transcript", "--origin", "current", "--since", Stamp(3)]);
    ExpectLines(owned, 8);
    Require(Item(owned).GetProperty("turn_id").ValueKind == JsonValueKind.Null,
        "The fork's own message was attributed to a turn from the copied prefix.");
    ExpectLines(await Query(child, ["transcript", "--origin", "inherited"]), 2);
    ExpectLines(await Query(child, ["transcript", "--origin", "unknown"]), 5);

    static string Settings(int line, string thread) => Record(line, "event_msg", new JsonObject
    {
        ["type"] = "thread_settings_applied", ["thread_id"] = thread,
    });
}

async Task DamagedHistory()
{
    string thread = Guid.NewGuid().ToString();
    string path = RolloutPath(sessions, thread);
    string question = "\u95ee\u9898";
    string answer = "\u56de\u590d \U0001f680";
    string prefix = Record(1, "session_meta", new JsonObject { ["id"] = thread }) + Message(2, question);
    const string broken = "{\"type\":\"response_item\",\"payload\":{\n";
    string oldMessage = Message(4, "old SURROGATE").Replace("SURROGATE", @"\ud800", StringComparison.Ordinal);
    string valid = prefix + broken + oldMessage + Message(5, answer);
    File.WriteAllText(path, valid + """{"type":""", utf8);

    await ExpectError(thread, ["transcript"], "invalid_rollout", line: 3);
    JsonElement first = await Query(thread, ["transcript", "--salvage", "--limit", "2"]);
    ExpectLines(first, 2, 4);
    Require(Item(first).GetProperty("text").GetString() == question &&
        Item(first, 1).GetProperty("text").GetString() == "old \ufffd",
        "Unicode text or a legacy surrogate was rendered incorrectly.");
    string cursor = first.GetProperty("next_cursor").GetString()
        ?? throw new InvalidOperationException("The first salvage page did not return a cursor.");
    JsonElement second = await Query(thread, ["transcript", "--salvage", "--limit", "2", "--cursor", "-"],
        cursor + "\r\n");
    ExpectLines(second, 5);
    Require(Item(second).GetProperty("text").GetString() == answer &&
        second.GetProperty("next_cursor").ValueKind == JsonValueKind.Null,
        "The continuation did not return the last UTF-8 message.");
    JsonElement damage = second.GetProperty("damaged_records").GetProperty("items");
    Require(damage.GetArrayLength() == 2 &&
        damage[0].GetProperty("line").GetInt32() == 3 &&
        damage[0].GetProperty("byte_offset").GetInt32() == utf8.GetByteCount(prefix) &&
        damage[0].GetProperty("reason").GetString() == "invalid_json" &&
        damage[1].GetProperty("line").GetInt32() == 6 &&
        damage[1].GetProperty("reason").GetString() == "partial_tail",
        "Salvage did not distinguish malformed records from an incomplete tail.");

    File.WriteAllText(path, valid.TrimEnd('\n'), utf8);
    JsonElement completeTail = await Query(thread, ["transcript", "--salvage", "--last", "1"]);
    ExpectLines(completeTail, 5);
    Require(completeTail.GetProperty("damaged_records").GetProperty("count").GetInt32() == 1,
        "A valid final line without a terminator was reported as damaged.");
}

async Task ToolDetails()
{
    string thread = Guid.NewGuid().ToString();
    const string privateArgument = "only-visible-to-tool-input";
    const string privateOutput = "only-visible-to-tool-output";
    const string outputLine = "\u8f93\u51fa \U0001f680";
    File.WriteAllText(RolloutPath(sessions, thread),
        Record(1, "session_meta", new JsonObject { ["id"] = thread }) +
        Record(2, "response_item", new JsonObject
        {
            ["type"] = "function_call", ["name"] = "exec_command", ["call_id"] = "call-verify",
            ["arguments"] = """{"cmd":"only-visible-to-tool-input","nested":[true,"\u6821\u9a8c",3]}""",
        }) +
        Record(3, "response_item", new JsonObject
        {
            ["type"] = "function_call_output", ["call_id"] = "call-verify",
            ["output"] = $"{privateOutput}\n{outputLine}\nlast line",
        }), utf8);

    JsonElement metadata = await Query(thread, ["search", "call-verify", "--tool", "exec_command"]);
    ExpectLines(metadata, 2, 3);
    foreach ((JsonElement row, string hidden) in new[] { (Item(metadata), privateArgument), (Item(metadata, 1), privateOutput) })
    {
        Require(!row.GetRawText().Contains(hidden, StringComparison.Ordinal), "Tool metadata leaked a body.");
        string reference = row.GetProperty("ref").GetString()!;
        JsonElement reopened = await Query(thread, ["read", "--ref", "-"], reference + "\n");
        Require(!reopened.GetRawText().Contains(hidden, StringComparison.Ordinal), "A generic reference leaked a tool body.");
    }

    string inputId = Item(metadata).GetProperty("input_id").GetString()!;
    string canonicalPath = Item(metadata).GetProperty("path").GetString()!;
    string legacyInputId = LegacyReference.Create(canonicalPath, 2, "input");
    Require(LegacyReference.IsCompact(inputId, 36), "Tool metadata did not emit a compact input ID.");
    JsonElement input = await Query(thread, ["tool-input", "--id", "-", "--pointer", "/arguments/nested"], inputId + "\n");
    JsonElement value = input.GetProperty("value");
    Require(value.GetArrayLength() == 3 && value[0].GetBoolean() &&
        value[1].GetString() == "\u6821\u9a8c" && value[2].GetInt32() == 3,
        "The tool input pointer did not preserve JSON value types.");
    Require(JsonElement.DeepEquals(await Query(thread,
        ["tool-input", "--id", legacyInputId, "--pointer", "/arguments/nested"]), input),
        "A legacy tool input ID did not return the same pointer value with a compact ID.");
    string outputId = Item(metadata, 1).GetProperty("output_id").GetString()!;
    string legacyOutputId = LegacyReference.Create(canonicalPath, 3, "output");
    Require(LegacyReference.IsCompact(outputId, 36), "Tool metadata did not emit a compact output ID.");
    JsonElement details = await Query(thread, ["tool-output", "--id", "-", "--lines", "2:2"], outputId + "\n");
    Require(details.GetProperty("items").GetArrayLength() == 1 &&
        Item(details).GetProperty("text").GetString() == outputLine + "\n" &&
        details.GetProperty("next_cursor").ValueKind == JsonValueKind.Null,
        "The direct tool output range returned the wrong line.");
    Require(JsonElement.DeepEquals(await Query(thread, ["tool-output", "--id", legacyOutputId, "--lines", "2:2"]), details),
        "A legacy tool output ID did not return the same line range with a compact ID.");

    JsonElement firstPage = await Query(thread, ["tool-output", "--id", outputId, "--lines", "3", "--budget-chars", "5"]);
    string cursor = firstPage.GetProperty("next_cursor").GetString()!;
    string legacyCursor = $"t.{legacyOutputId.Replace(':', '.')}.3.0.5.0.5";
    JsonElement secondPage = await Query(thread, ["tool-output", "--cursor", cursor]);
    JsonElement legacySecondPage = await Query(thread, ["tool-output", "--cursor", legacyCursor]);
    Require(JsonElement.DeepEquals(legacySecondPage, secondPage) &&
        secondPage.GetProperty("next_cursor").GetString()!.StartsWith($"t.{outputId}.", StringComparison.Ordinal),
        "A legacy tool cursor did not resume the same page and issue a cursor with a compact ID.");
}

async Task CompactionRecovery()
{
    const string imageData = "iVBORw0KGgoAAAANSUhEUgAAAAwAAAAGCAYAAAD37n+BAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAAWSURBVChTY/i/lOE/KZgBXYAQHg4aACHFvdn3n82xAAAAAElFTkSuQmCC";
    const string retainedImage = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/OeYAAAAASUVORK5CYII=";
    const string retainedMessage = "Message carried forward";
    string thread = Guid.NewGuid().ToString();
    string localImage = Path.Combine(home, "local-image.png");
    File.WriteAllBytes(localImage, Convert.FromBase64String(imageData));
    File.WriteAllText(RolloutPath(sessions, thread),
        Record(1, "session_meta", new JsonObject { ["id"] = thread }) +
        Record(2, "event_msg", Completed("Asynchronous assistant message")) +
        Record(3, "event_msg", new JsonObject
        {
            ["type"] = "agent_message", ["delivery"] = "async", ["message"] = "Legacy asynchronous message",
        }) +
        Record(4, "event_msg", Completed(retainedMessage)) +
        Record(5, "response_item", Generated(imageData)) +
        Record(6, "response_item", Generated(retainedImage)) +
        Record(7, "response_item", new JsonObject
        {
            ["type"] = "function_call_output", ["call_id"] = "call-image",
            ["output"] = new JsonArray(new JsonObject { ["type"] = "input_image", ["image_url"] = localImage }),
        }) +
        Record(8, "compacted", new JsonObject
        {
            ["window_number"] = 1,
            ["replacement_history"] = new JsonArray(new JsonObject
            {
                ["type"] = "message", ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = retainedMessage }),
            }, new JsonObject
            {
                ["type"] = "message", ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "input_image", ["image_url"] = "data:image/png;base64," + retainedImage,
                }),
            }),
        }), utf8);

    ExpectLines(await Query(thread, ["transcript", "asynchronous", "--role", "assistant"]), 3);
    JsonElement asyncHit = Item(await Query(thread, ["transcript", "Asynchronous", "--phase", "final", "--last", "1"]));
    Require(asyncHit.GetProperty("line").GetInt32() == 2 && asyncHit.GetProperty("delivery").GetString() == "async",
        "A keyword query should include asynchronous final messages.");

    JsonElement recovery = await Query(thread, ["recover"]);
    Require(recovery.GetProperty("status").GetString() == "ok" && recovery.GetProperty("candidate_count").GetInt32() == 2,
        "Recovery did not count exactly the missing asynchronous messages.");
    JsonElement messages = recovery.GetProperty("messages");
    Require(messages.EnumerateArray().Select(message => message.GetProperty("line").GetInt32()).SequenceEqual([2, 3])
        && messages[0].GetProperty("text").GetString() == "Asynchronous assistant message"
        && messages[1].GetProperty("text").GetString() == "Legacy asynchronous message"
        && messages.EnumerateArray().All(message => message.GetProperty("role").GetString() == "assistant"),
        "Recovery did not return the original asynchronous assistant records.");
    JsonElement images = recovery.GetProperty("image_records");
    Require(recovery.GetProperty("image_candidate_count").GetInt32() == 1 &&
        images.GetArrayLength() == 1 && images[0].GetProperty("line").GetInt32() == 5,
        "Recovery did not return exactly the generated image missing from the replacement history.");
    JsonElement locals = recovery.GetProperty("local_images");
    Require(recovery.GetProperty("local_image_candidate_count").GetInt32() == 1 && locals.GetArrayLength() == 1 &&
        locals[0].GetProperty("line").GetInt32() == 7 && locals[0].GetProperty("path").GetString() == localImage &&
        locals[0].GetProperty("thread_id").GetString() == thread && locals[0].GetProperty("origin").GetString() == "current",
        "Recovery did not preserve the source of the local attachment.");
    string imageId = images[0].GetProperty("images")[0].GetProperty("image_id").GetString()!;
    string exportDir = Path.Combine(home, "recovered-images");
    JsonElement export = await Query(thread, ["export-image", "--id", imageId, "--original", "--output-dir", exportDir]);
    string imagePath = export.GetProperty("images")[0].GetProperty("original_file").GetString()!;
    Require(File.ReadAllBytes(imagePath).SequenceEqual(Convert.FromBase64String(imageData)),
        "The recovered image ID did not export the original bytes.");

    static JsonObject Completed(string text) => new()
    {
        ["type"] = "item_completed",
        ["item"] = new JsonObject
        {
            ["type"] = "AgentMessage", ["delivery"] = "async", ["phase"] = "final_answer",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "Text", ["text"] = text }),
        },
    };

    static JsonObject Generated(string result) => new()
    {
        ["type"] = "image_generation_call", ["status"] = "completed", ["result"] = result,
    };
}

async Task RealtimeAndMcpRecovery()
{
    const string missingImage = "iVBORw0KGgoAAAANSUhEUgAAAAwAAAAGCAYAAAD37n+BAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAAWSURBVChTY/i/lOE/KZgBXYAQHg4aACHFvdn3n82xAAAAAElFTkSuQmCC";
    const string retainedImage = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/OeYAAAAASUVORK5CYII=";
    string thread = Guid.NewGuid().ToString();
    File.WriteAllText(RolloutPath(sessions, thread),
        Record(1, "session_meta", new JsonObject { ["id"] = thread }) +
        Record(2, "realtime_item", new JsonObject
        {
            ["type"] = "transcript_segment", ["role"] = "user", ["text"] = "Missing voice request",
        }) +
        Record(3, "realtime_item", new JsonObject
        {
            ["type"] = "transcript_segment", ["role"] = "user", ["text"] = "Shared words",
        }) +
        Record(4, "realtime_item", new JsonObject
        {
            ["type"] = "frame", ["channels"] = new JsonObject
            {
                ["voice_transcript"] = new JsonObject { ["role"] = "assistant", ["text"] = "Shared words" },
            },
        }) +
        Record(5, "event_msg", new JsonObject
        {
            ["type"] = "mcp_tool_call_end", ["call_id"] = "call-mcp",
            ["result"] = new JsonObject { ["Ok"] = new JsonObject
            {
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = retainedImage },
                    new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = missingImage },
                    new JsonObject { ["type"] = "image", ["mimeType"] = "image/svg+xml", ["data"] = "PHN2Zy8+" }),
            } },
        }) +
        Record(6, "event_msg", new JsonObject
        {
            ["type"] = "item_completed", ["item"] = new JsonObject
            {
                ["type"] = "McpToolCall", ["id"] = "call-mcp", ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "resource",
                        ["resource"] = new JsonObject { ["mimeType"] = "image/png", ["blob"] = missingImage },
                    }),
                },
            },
        }) +
        Record(7, "compacted", new JsonObject
        {
            ["window_number"] = 1, ["replacement_history"] = new JsonArray(new JsonObject
            {
                ["type"] = "message", ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = "Shared words" }),
            }, new JsonObject
            {
                ["type"] = "function_call_output", ["call_id"] = "call-mcp",
                ["output"] = new JsonArray(new JsonObject
                {
                    ["type"] = "input_image", ["image_url"] = "data:image/png;base64," + retainedImage,
                }),
            }),
        }), utf8);

    ExpectLines(await Query(thread, ["transcript", "Shared words", "--role", "user"]), 3);
    ExpectLines(await Query(thread, ["transcript", "Shared words", "--role", "assistant", "--last", "1"]), 4);

    JsonElement recovery = await Query(thread, ["recover"]);
    JsonElement messages = recovery.GetProperty("messages");
    Require(recovery.GetProperty("status").GetString() == "ok" && recovery.GetProperty("candidate_count").GetInt32() == 2
        && messages.GetArrayLength() == 2 && messages[0].GetProperty("line").GetInt32() == 2
        && messages[0].GetProperty("role").GetString() == "user" && messages[0].GetProperty("text").GetString() == "Missing voice request"
        && messages[1].GetProperty("line").GetInt32() == 4 && messages[1].GetProperty("role").GetString() == "assistant"
        && messages[1].GetProperty("text").GetString() == "Shared words",
        "Recovery should match voice transcripts to retained messages by role and body.");
    JsonElement images = recovery.GetProperty("image_records");
    Require(recovery.GetProperty("image_candidate_count").GetInt32() == 2 && images.GetArrayLength() == 2
        && images[0].GetProperty("line").GetInt32() == 5 && images[0].GetProperty("images")[0].GetProperty("part").GetInt32() == 2
        && images[1].GetProperty("line").GetInt32() == 6 && images[1].GetProperty("role").GetString() == "tool",
        "Recovery should include each event-only MCP image once and exclude the retained MCP image.");
    JsonElement user = await Query(thread, ["recover", "--role", "user", "--max-messages", "1", "--max-chars", "7"]);
    Require(user.GetProperty("candidate_count").GetInt32() == 1 && user.GetProperty("messages").GetArrayLength() == 1 &&
        user.GetProperty("messages")[0].GetProperty("text").GetString() == "Missing" &&
        JsonElement.DeepEquals(user.GetProperty("image_records"), images),
        "Recovery should filter by role before counting and truncating messages, without filtering tool images.");
    JsonElement both = await Query(thread, ["recover", "--role", "user", "--role", "assistant"]);
    Require(JsonElement.DeepEquals(both.GetProperty("messages"), messages),
        "Repeated recovery roles should include messages from both roles.");
    string id = images[1].GetProperty("images")[0].GetProperty("image_id").GetString()!;
    var exported = await Query(thread, ["export-image", "--id", id, "--original", "--output-dir", Path.Combine(home, "mcp-recovery")]);
    string file = exported.GetProperty("images")[0].GetProperty("original_file").GetString()!;
    Require(File.ReadAllBytes(file).SequenceEqual(Convert.FromBase64String(missingImage)), "Recovered MCP image ID returned wrong content.");
}

async Task<JsonElement> Query(string thread, string[] arguments, string? stdin = null)
{
    var result = await Invoke(thread, arguments, stdin);
    Require(result.Status == 0 && result.Error.Length == 0,
        $"{arguments[0]} should succeed with JSON stdout. Exit {result.Status}. {result.Error}");
    return JsonElement.Parse(result.Output);
}

async Task ExpectError(string thread, string[] arguments, string code, int? line = null)
{
    var result = await Invoke(thread, arguments);
    int status = code == "invalid_arguments" ? 2 : 1;
    Require(result.Status == status && result.Output.Length == 0,
        $"{arguments[0]} should fail with JSON stderr. Exit {result.Status}.");
    JsonElement error = JsonElement.Parse(result.Error).GetProperty("error");
    Require(error.GetProperty("code").GetString() == code &&
        (line is null || error.GetProperty("line").GetInt32() == line),
        $"Expected {code} at line {line?.ToString() ?? "(any)"}. Got {result.Error}");
}

async Task<(int Status, string Output, string Error)> Invoke(string thread, string[] arguments, string? stdin = null)
{
    var start = new ProcessStartInfo(cli)
    {
        WorkingDirectory = home, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
    };
    start.Environment["CODEX_HOME"] = home;
    start.Environment["CODEX_SQLITE_HOME"] = home;
    start.Environment["CODEX_THREAD_ID"] = thread;
    foreach (string argument in arguments)
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("The CLI did not start.");
    Task<string> output = process.StandardOutput.ReadToEndAsync();
    Task<string> error = process.StandardError.ReadToEndAsync();
    if (stdin is not null)
        await process.StandardInput.WriteAsync(stdin);
    process.StandardInput.Close();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try
    {
        await process.WaitForExitAsync(deadline.Token);
    }
    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
    {
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
        throw new TimeoutException($"{arguments[0]} timed out.");
    }
    return (process.ExitCode, await output, await error);
}

static string Record(int line, string type, JsonObject payload) => new JsonObject
{
    ["timestamp"] = Stamp(line), ["ordinal"] = line, ["type"] = type, ["payload"] = payload,
}.ToJsonString() + "\n";

static string Message(int line, string text) => Record(line, "response_item", new JsonObject
{
    ["type"] = "message", ["role"] = "user",
    ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text }),
});

static string Checkpoint(int line, int window) => Record(line, "compacted", new JsonObject { ["window_number"] = window });

static string Stamp(int line) => FormattableString.Invariant($"2026-01-01T00:00:{line:00}Z");

static string RolloutPath(string directory, string thread) =>
    Path.Combine(directory, $"rollout-2026-01-01T00-00-00-{thread}.jsonl");

static JsonElement Item(JsonElement page, int index = 0) => page.GetProperty("items")[index];

static void ExpectLines(JsonElement page, params int[] lines)
{
    int[] actual = page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("line").GetInt32()).ToArray();
    Require(actual.SequenceEqual(lines),
        $"Expected lines [{string.Join(", ", lines)}]. Got [{string.Join(", ", actual)}].");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static string PackagedCli([CallerFilePath] string source = "") =>
    Path.Combine(Path.GetDirectoryName(source)!, "..", "bin", "Thread-Memory.exe");
