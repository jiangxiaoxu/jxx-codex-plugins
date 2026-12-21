#:property PublishAot=false

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

if (args.Length > 1)
{
    Console.Error.WriteLine("Usage: dotnet run --file verify-memory.cs -- [Thread-Memory.exe]");
    return 2;
}

string cli = Path.GetFullPath(args.FirstOrDefault() ??
    Environment.GetEnvironmentVariable("THREAD_MEMORY_TEST_CLI_EXE") ?? PackagedCli());
if (!File.Exists(cli))
{
    Console.Error.WriteLine("Thread-Memory.exe was not found. Build the Native AOT CLI or pass its path.");
    return 2;
}

const int Limit = 32 * 1024;
const int NoticeThreshold = 20 * 1024;
const int UrgentThreshold = 26 * 1024;
const string CompactionRequirement = "Compaction required. Condense and save if maintenance is in scope.";
const string UrgentCompactionRequirement = "Urgent compaction required. If maintenance is in scope, condense and save before continuing.";
string sandbox = Directory.CreateTempSubdirectory("thread-memory-note-").FullName;
string scenario = "UTF-8 notes, CLI thread selection, and lazy fork isolation";

try
{
    SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    await VerifyFork(NewHome("fork"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "isolated subagent notes and explicit reads of the current direct parent's notes";
    await VerifySpawn(NewHome("spawn"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "parent selection requires a spawn and is exclusive to read-only actions";
    await VerifyParentSelection(NewHome("parent-selection"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "UTF-8 note limits, compaction guidance, and rejection of empty writes";
    await VerifyBounds(NewHome("bounds"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "other-note directory, explicit IDs, exact Markdown, and topic archival";
    await VerifyTopics(NewHome("topics"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "overview, ordered batch reads, partial failures, and self-read times";
    await VerifyCombinedReads(NewHome("combined-reads"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "topic size and description guidance on stderr";
    await VerifyTopicGuidance(NewHome("topic-guidance"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "legacy main-note revisions and read timestamp survive topic writes";
    await VerifyLegacyMain(NewHome("migration"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "topic fork snapshots across archival and same-ID recreation";
    await VerifyTopicFork(NewHome("topic-fork"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "topic archival while an original fork rollout is locked";
    await VerifyLockedFork(NewHome("locked-fork"));
    Console.WriteLine($"Passed {scenario}.");
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
    or TimeoutException or JsonException or SqliteException)
{
    Console.Error.WriteLine($"Failed {scenario}: {error.Message}");
    return 1;
}
finally
{
    Directory.Delete(sandbox, recursive: true);
}

async Task VerifyFork(string home)
{
    string parent = MakeRollout(home);
    AssertRead(await Query(home, parent, ["read", "--note", "main"]), "");

    const string Original = "Goal\n\u76ee\u6807 \U0001f3af\nNext";
    string first = await Query(home, parent, ["write", "--note", "main"], stdin: $"\uFEFF{Original}\r\n");
    AssertSaved(first, Original);
    AssertRead(await Query(home, parent, ["read", "--note", "main"]), Original);

    string child = MakeRollout(home, parent, DateTime.UtcNow.ToString("O"));
    const string NewerParent = "Goal\nParent after fork\nNext";
    AssertSaved(await Query(home, parent, ["write", "--note", "main"], stdin: NewerParent), NewerParent);
    AssertRead(await Query(home, parent, ["--thread", child, "read", "--note", "main"]), Original);

    const string ChildLine = "\u5b50\u7ebf\u7a0b \U0001f680";
    const string ChildNote = $"Goal\n{ChildLine}\nReview";
    AssertSaved(await Query(home, parent, ["write", "--note", "main", "--thread", child], stdin: ChildNote), ChildNote);
    AssertRead(await Query(home, child, ["read", "--note", "main"]), ChildNote);
    AssertRead(await Query(home, parent, ["read", "--note", "main"]), NewerParent);
}

async Task VerifySpawn(string home)
{
    string root = MakeRollout(home);
    const string Original = "Root before spawn";
    string originalTopic = Topic(Original, "Original Markdown");
    AssertSaved(await Query(home, root, ["write", "--note", "main"], Original), Original);
    await AssertTopicSaved(home, root, "shared", originalTopic, created: true);
    await AssertNoteRead(home, root, "main", Original);
    await AssertNoteRead(home, root, "shared", originalTopic);
    using var database = OpenMemoryDatabase(home);
    using var sql = database.CreateCommand();
    sql.CommandText = "UPDATE memory_reads SET last_read_us = 1; UPDATE topic_reads SET last_read_us = 1;";
    Require(sql.ExecuteNonQuery() == 2, "Could not seed the parent's self-read timestamps.");

    // fork_turns=none has only a spawn parent. With all, both parent fields are present.
    string birth = DateTime.UtcNow.ToString("O");
    string none = MakeRollout(home, timestamp: birth, spawnParent: root);
    string all = MakeRollout(home, root, birth, spawnParent: root);
    AssertRead(await Query(home, none, ["read", "--parent", "--note", "main"]), Original);
    AssertRead(await Query(home, none, ["read", "--parent", "--note", "shared"]), originalTopic);
    const string Later = "Root after spawn";
    string laterTopic = Topic(Later, "Updated Markdown");
    AssertSaved(await Query(home, root, ["write", "--note", "main"], Later), Later);
    await AssertTopicSaved(home, root, "shared", laterTopic, created: false);
    await AssertTopicSaved(home, root, "late", laterTopic, created: true);

    string directory = await Query(home, root, ["topics"]);
    foreach (string[] selector in new string[][] { ["--parent"], ["--thread", root] })
    {
        AssertRead(await Query(home, none, ["overview", .. selector]), directory + "\n" + Later);
        AssertRead(await Query(home, none, ["read", .. selector, "--note", "late", "--note", "main"]),
            $"## Note `late`\n\n{laterTopic}\n\n## Note `main`\n\n{Later}");
    }
    foreach (string thread in new[] { none, all })
    {
        AssertTopics(await Query(home, thread, ["topics"]));
        await AssertNoteRead(home, thread, "main", "");
        await AssertMemoryError(home, thread, ["read", "--note", "shared"], "note_not_found");
        AssertTopics(await Query(home, thread, ["topics", "--parent"]), ("late", Later), ("shared", Later));
        AssertRead(await Query(home, thread, ["read", "--parent", "--note", "main"]), Later);
        AssertRead(await Query(home, thread, ["read", "--parent", "--note", "shared"]), laterTopic);
    }
    sql.CommandText = """
        SELECT (SELECT MAX(last_read_us) FROM memory_reads) = 1
           AND (SELECT MAX(last_read_us) FROM topic_reads) = 1
        """;
    Require(sql.ExecuteScalar() is 1L, "Cross-thread reads advanced self-read timestamps.");

    // The direct parent has no notes yet. Do not fall back to the root.
    string nested = MakeRollout(home, timestamp: DateTime.UtcNow.ToString("O"), spawnParent: none);
    AssertTopics(await Query(home, nested, ["topics", "--parent"]));
    AssertRead(await Query(home, nested, ["read", "--parent", "--note", "main"]), "");
    await AssertMemoryError(home, nested, ["read", "--parent", "--note", "shared"], "note_not_found");
    CliResult parentRead = await Invoke(home, nested,
        ["read", "--parent", "--note", "shared", "--note", "main", "--note", "other"], stdin: null);
    Require(parentRead.ExitCode == 1 && parentRead.Stdout == "## Note `main`\n\n" &&
        parentRead.Stderr == "Failed [note_not_found]: Missing 'shared', 'other'. Run memory topics --parent.\n",
        "A missing parent topic should keep the parent lookup hint and the empty parent main section.");

    const string Local = "Direct parent's local notes";
    string localTopic = Topic(Local, "Agent Markdown");
    AssertSaved(await Query(home, none, ["write", "--note", "main"], Local), Local);
    await AssertTopicSaved(home, none, "shared", localTopic, created: true);
    string second = MakeRollout(home, none, DateTime.UtcNow.ToString("O"), spawnParent: none);
    foreach (string thread in new[] { nested, second })
    {
        AssertTopics(await Query(home, thread, ["topics", "--parent"]), ("shared", Local));
        AssertRead(await Query(home, thread, ["read", "--parent", "--note", "main"]), Local);
        AssertRead(await Query(home, thread, ["read", "--parent", "--note", "shared"]), localTopic);
        AssertTopics(await Query(home, thread, ["topics"]));
        await AssertNoteRead(home, thread, "main", "");
    }
    const string Final = "Direct parent after second spawn";
    AssertSaved(await Query(home, none, ["write", "--note", "main"], Final), Final);
    await Query(home, none, ["delete", "shared"]);
    AssertRead(await Query(home, second, ["read", "--parent", "--note", "main"]), Final);
    AssertTopics(await Query(home, second, ["topics", "--parent"]));
    await AssertMemoryError(home, second, ["read", "--parent", "--note", "shared"], "note_not_found");
    AssertTopics(await Query(home, none, ["topics"]));
    await AssertNoteRead(home, none, "main", Final);
    AssertTopics(await Query(home, all, ["topics"]));
    await AssertNoteRead(home, root, "main", Later);
    await AssertNoteRead(home, root, "shared", laterTopic);

    // Preserve both empty and populated snapshots saved by an older plugin.
    string empty = MakeRollout(home, timestamp: birth, spawnParent: root);
    string existing = MakeRollout(home, timestamp: birth, spawnParent: root);
    sql.CommandText = """
        INSERT INTO topic_fork_initializations (thread_id) VALUES ($empty), ($thread);
        INSERT INTO memory_revisions (thread_id, summary, updated_us, effective_us) VALUES ($thread, $original, 1, 2);
        INSERT INTO topic_revisions (thread_id, note_id, description, markdown, updated_us, effective_us)
            VALUES ($thread, 'shared', $original, $topic, 1, 2);
        """;
    sql.Parameters.AddWithValue("$empty", empty);
    sql.Parameters.AddWithValue("$thread", existing);
    sql.Parameters.AddWithValue("$original", Original);
    sql.Parameters.AddWithValue("$topic", originalTopic);
    sql.ExecuteNonQuery();
    AssertTopics(await Query(home, empty, ["topics"]));
    await AssertNoteRead(home, empty, "main", "");
    AssertRead(await Query(home, existing, ["read", "--parent", "--note", "main"]), Later);
    AssertTopics(await Query(home, existing, ["topics"]), ("shared", Original));
    await AssertNoteRead(home, existing, "main", Original);
    await AssertNoteRead(home, existing, "shared", originalTopic);
}

async Task VerifyParentSelection(string home)
{
    string root = MakeRollout(home);
    string birth = DateTime.UtcNow.ToString("O");
    string fork = MakeRollout(home, root, birth);
    string malformed = MakeRollout(home, root, birth, spawnParent: "invalid UUID");
    foreach (string thread in new[] { root, fork, malformed, "", "invalid UUID" })
        await AssertMemoryError(home, thread, ["topics", "--parent"], "invalid_input");

    // Local operations must work even if the spawn parent has no available rollout.
    string missing = Guid.NewGuid().ToString();
    string isolated = MakeRollout(home, missing, birth, spawnParent: missing);
    AssertTopics(await Query(home, isolated, ["topics"]));
    AssertSaved(await Query(home, isolated, ["write", "--note", "main"], "Local"), "Local");
    await AssertNoteRead(home, isolated, "main", "Local");

    string child = MakeRollout(home, timestamp: birth, spawnParent: root);
    await AssertMemoryError(home, root, ["overview", "--parent"], "invalid_input");
    await AssertMemoryError(home, child, ["overview", "--parent", "--thread", root], "invalid_arguments", 2);
    await AssertMemoryError(home, child, ["topics", "--parent", "--thread", root], "invalid_arguments", 2);
    await AssertMemoryError(home, child, ["--thread", child, "read", "--parent", "--note", "main"], "invalid_arguments", 2);
    await AssertMemoryError(home, child, ["read", "--parent"], "invalid_arguments", 2);
    await AssertMemoryError(home, child, ["topics", "--parent", "--parent"], "invalid_arguments", 2);
    await AssertMemoryError(home, child, ["topics", $"--parent={root}"], "invalid_arguments", 2);
    await AssertMemoryError(home, child, ["write", "--parent", "--note", "main"], "invalid_arguments", 2, stdin: "Replacement");
    await AssertMemoryError(home, child, ["delete", "shared", "--parent"], "invalid_arguments", 2);
    foreach (string action in new[] { "overview", "topics", "read", "write", "delete" })
    {
        string help = await Query(home, child, [action, "--help"]);
        Require(help.Contains("--parent", StringComparison.Ordinal) == (action is "overview" or "topics" or "read"),
            $"Unexpected --parent availability in memory {action} help.");
        if (action == "read")
            Require(help.Contains("--note ID [--note ID ...]", StringComparison.Ordinal),
                "Read help should show how to request multiple notes.");
    }
}

async Task VerifyBounds(string home)
{
    string thread = MakeRollout(home);
    const string Heading = "Goal\n";
    const string Multibyte = "\u754c";

    string atThreshold = Heading + new string('x', NoticeThreshold - Encoding.UTF8.GetByteCount(Heading + Multibyte)) + Multibyte;
    string aboveThresholdNote = atThreshold + "x";
    string atUrgentThreshold = atThreshold + new string('x', UrgentThreshold - NoticeThreshold);
    foreach (string note in new[] { atThreshold, aboveThresholdNote, atUrgentThreshold, atUrgentThreshold + "x" })
    {
        await AssertNoteWritten(home, thread, "main", note, note, "saved");
        await AssertNoteRead(home, thread, "main", note);
    }

    const int ReportedNoteBytes = 26_798; // 26.17 KiB in the reported case.
    string largeNote = atThreshold + new string('x', ReportedNoteBytes - NoticeThreshold);
    await AssertNoteWritten(home, thread, "main", largeNote, largeNote, "saved");
    await AssertNoteRead(home, thread, "main", largeNote);
    string shorterNote = atThreshold + new string('x', 3 * 1024);
    await AssertNoteWritten(home, thread, "main", shorterNote, shorterNote, "saved");
    const string CompactedNote = Heading + "Resume with the current decision.";
    await AssertNoteWritten(home, thread, "main", CompactedNote, CompactedNote, "saved");
    await AssertNoteRead(home, thread, "main", CompactedNote);

    string body = new string('x', Limit - Encoding.UTF8.GetByteCount(Heading + Multibyte)) + Multibyte;
    string atLimit = Heading + body;
    await AssertNoteWritten(home, thread, "main", $"\uFEFF{atLimit}\r\n", atLimit, "saved");
    await AssertNoteRead(home, thread, "main", atLimit);

    string crossingLimit = atLimit.Insert(atLimit.Length - Multibyte.Length, "x");
    await AssertOversizedWrite(home, thread, "main", crossingLimit);
    await AssertNoteRead(home, thread, "main", atLimit);

    const string FailurePrefix = "Failed [invalid_input]: ";
    string longSpaces = new(' ', Limit * 3);
    string longUnicodeWhitespace = "\uFEFF\t" + string.Concat(Enumerable.Repeat("\u00a0\u2003\u3000\r\n", Limit));
    foreach (string blank in new[] { "\r\n \t\r\n", longSpaces, longUnicodeWhitespace })
    {
        CliResult error = await Invoke(home, thread, ["write", "--note", "main"], blank);
        Require(error.ExitCode == 1 && error.Stdout.Length == 0 &&
            error.Stderr.TrimEnd('\r', '\n') == FailurePrefix + "memory write requires a nonempty UTF-8 note on stdin",
            "A blank write did not return the expected invalid_input error.");
        await AssertNoteRead(home, thread, "main", atLimit);
    }

    foreach (byte[] invalidTail in new byte[][] { [0xff], [0xe2, 0x82] })
    {
        byte[] invalidNote = [.. Encoding.UTF8.GetBytes(Heading + longSpaces), .. invalidTail];
        CliResult error = await Invoke(home, thread, ["write", "--note", "main"], stdin: null, rawInput: invalidNote);
        Require(error.ExitCode == 1 && error.Stdout.Length == 0 && error.Stderr.StartsWith(FailurePrefix, StringComparison.Ordinal),
            "An oversized write with malformed UTF-8 should report invalid_input.");
        await AssertNoteRead(home, thread, "main", atLimit);
    }

    string original = longSpaces + Multibyte;
    await AssertOversizedWrite(home, thread, "main", original);
    await AssertNoteRead(home, thread, "main", atLimit);
    string condensed = original.TrimStart();
    AssertSaved(await Query(home, thread, ["write", "--note", "main"], stdin: condensed), condensed);
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), Multibyte);

    CliResult brokenPipe = await Invoke(home, thread, ["write", "--note", "main"], aboveThresholdNote, closeStdout: true);
    Require(brokenPipe.ExitCode == 141 && brokenPipe.Stderr.Length == 0,
        $"A closed receipt pipe should exit quietly with 141, got {brokenPipe.ExitCode}: {brokenPipe.Stderr}");
    await AssertNoteRead(home, thread, "main", aboveThresholdNote);
}

async Task VerifyTopics(string home)
{
    string thread = MakeRollout(home);
    string other = MakeRollout(home);
    string memoryHelp = (await Query(home, thread, ["--help"])).ReplaceLineEndings("\n");
    Require(memoryHelp.Contains("Thread-Memory memory overview\n", StringComparison.Ordinal) &&
        memoryHelp.Contains("Thread-Memory memory topics\n", StringComparison.Ordinal) &&
        memoryHelp.Contains("Thread-Memory memory read --note main\n", StringComparison.Ordinal) &&
        memoryHelp.Contains("Thread-Memory memory read --note ID\n", StringComparison.Ordinal) &&
        memoryHelp.Contains("memory write --note ID", StringComparison.Ordinal),
        "Memory help should show how to find a topic ID and use it to read or replace that topic.");
    string help = await Query(home, thread, ["topics", "--help"]);
    Require(help.Contains("Markdown list", StringComparison.Ordinal) &&
        help.Contains("memory read --note ID", StringComparison.Ordinal) &&
        !help.Split('\n').Any(line => line.TrimStart().StartsWith("--note", StringComparison.Ordinal)),
        "Topics help should route to a topic read without presenting --note as a directory option.");
    AssertTopics(await Query(home, thread, ["topics"]));
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), "");
    await AssertMemoryError(home, thread, ["topics", "--note", "first"], "invalid_arguments", 2);
    await AssertMemoryError(home, thread, ["overview", "--note", "main"], "invalid_arguments", 2);
    await AssertMemoryError(home, thread, ["delete"], "invalid_arguments", 2);
    await AssertMemoryError(home, thread, ["delete", "--note", "first"], "invalid_arguments", 2);
    await AssertMemoryError(home, thread, ["delete", "main"], "invalid_note_id");
    await AssertMemoryError(home, thread, ["read", "--note", "first"], "note_not_found");

    const string Main = "## Current task\r\nCheck independent notes.";
    AssertSaved(await Query(home, thread, ["write", "--note", "main"], stdin: Main), Main);
    await AssertMemoryError(home, thread, ["read"], "invalid_arguments", 2);
    await AssertMemoryError(home, thread, ["write"], "invalid_arguments", 2, stdin: "## Replacement\r\nMust not overwrite main.");
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), Main);
    AssertTopics(await Query(home, thread, ["topics"]));
    const string FirstDescription = "Output filenames, 目录, and \"prefixes\" U0001f3af";
    string first = Topic(FirstDescription, "## Layout\r\nKeep CRLF.\r\n\r\n", newline: "\r\n");
    await AssertTopicSaved(home, thread, "first", first, created: true, bom: true);
    string secondDescription = "Python workflow conversion " + new string('\u76ee', 60);
    string second = $"---\ndescription: \"{secondDescription}\"\n---\n\n## Nodes\n";
    await AssertTopicSaved(home, thread, "second", second, created: true);
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), Main);
    const string selectedId = "first";
    AssertTopics(await Query(home, thread, ["topics"]), (selectedId, FirstDescription), ("second", secondDescription));

    string replacement = Topic("Unexpected replacement", "Valid Markdown for either destination.");
    await AssertMemoryError(home, thread, ["delete", "first", "second"], "invalid_arguments", 2);
    await AssertMemoryError(home, thread, ["delete", "--note", "first", "--note", "second"], "invalid_arguments", 2);
    await AssertMemoryError(home, thread, ["read", "--note=", "--note", "main"], "invalid_arguments", 2);
    await AssertMemoryError(home, thread, ["write", "--note", selectedId, "--note", "main"],
        "invalid_arguments", 2, stdin: replacement);
    await AssertMemoryError(home, thread, ["write", "--note=main", $"--note={selectedId}"],
        "invalid_arguments", 2, stdin: replacement);
    await AssertMemoryError(home, thread, ["write", "--note", "main", "--thread", thread, $"--thread={other}"],
        "invalid_arguments", 2, stdin: replacement);
    await AssertMemoryError(home, thread, ["write", "--note", "main", "--codex-home", home, $"--codex-home={home}"],
        "invalid_arguments", 2, stdin: replacement);
    AssertRead(await Query(home, thread, ["read", "--note", "main", "--codex-home", home]), Main);
    AssertRead(await Query(home, other, ["read", "--note", "main"]), "");
    AssertRead(await Query(home, thread, ["read", "--note", selectedId]), first);
    AssertRead(await Query(home, thread, ["read", "--note", "second"]), second);
    AssertTopics(await Query(home, thread, ["topics", "--thread", other]));
    AssertTopics(await Query(home, other, ["topics", "--thread", thread]), ("first", FirstDescription), ("second", secondDescription));

    const string UpdatedDescription = "Output filenames and nested paths";
    string updated = Topic(UpdatedDescription, "## Rules\nUpdate the existing topic: 目录.");
    await AssertTopicSaved(home, thread, selectedId, updated, created: false);
    AssertRead(await Query(home, thread, ["read", "--note", selectedId]), updated);
    AssertTopics(await Query(home, thread, ["topics"]), ("first", UpdatedDescription), ("second", secondDescription));
    string[] update = ["write", "--note", "first"];
    await AssertMemoryError(home, thread, update, "empty_note", stdin: " \r\n\t");
    await AssertMemoryError(home, thread, update, "invalid_description", stdin: "Topic without a description header");
    await AssertMemoryError(home, thread, update, "invalid_description", stdin: "---\ndescription: \"\\n\"\n---\nBody");
    await AssertMemoryError(home, thread, update, "invalid_description",
        stdin: "---\ndescription: \"First line\\nSecond line\"\n---\nBody");
    string atThreshold = updated + new string('x', NoticeThreshold - Encoding.UTF8.GetByteCount(updated) - 2) + "\r\n";
    foreach (string note in new[] { atThreshold, atThreshold + "\n" })
    {
        await AssertTopicSaved(home, thread, selectedId, note, created: false);
        await AssertNoteRead(home, thread, selectedId, note);
    }

    string boundary = updated + new string('x', Limit - Encoding.UTF8.GetByteCount(updated));
    await AssertTopicSaved(home, thread, selectedId, boundary, created: false, bom: true);
    await AssertNoteRead(home, thread, selectedId, boundary);

    string oversizedDescription = Topic(new string('界', 5_500), "The escaped description alone exceeds the limit.");
    string oversizedBody = Topic("Unexpected replacement", new string('界', Limit / 3));
    foreach (string oversized in new[] { boundary + "x", boundary + "\r\n", oversizedBody, oversizedDescription })
    {
        await AssertOversizedWrite(home, thread, selectedId, oversized);
        await AssertNoteRead(home, thread, selectedId, boundary);
    }

    await AssertOversizedWrite(home, thread, "unwritten", oversizedBody);
    await AssertMemoryError(home, thread, ["read", "--note", "unwritten"], "note_not_found");
    string[] warnings = await ReadTopicWarnings(home, thread, (selectedId, UpdatedDescription), ("second", secondDescription));
    Require(warnings.Contains("- 'first' (32.00 KiB)"), "The directory should still report the existing topic's size after rejection.");

    string condensed = Topic(UpdatedDescription, "Record the handoff.");
    await AssertTopicSaved(home, thread, selectedId, condensed, created: false);
    AssertRead(await Query(home, thread, ["read", "--note", selectedId]), condensed);

    AssertRead(await Query(home, thread, ["read", "--note", "second"]), second);
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), Main);

    await AssertTopicSaved(home, other, "first", first, created: true);
    Require((await Query(home, thread, ["delete", "first"])).TrimEnd() == "Deleted topic note: first.",
        "The delete receipt did not name the deleted topic.");
    await AssertMemoryError(home, thread, ["read", "--note", "first"], "note_not_found");
    await AssertMemoryError(home, thread, ["delete", "first"], "note_not_found");
    AssertTopics(await Query(home, thread, ["topics"]), ("second", secondDescription));
    AssertRead(await Query(home, other, ["read", "--note", "first"]), first);
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), Main);
    await AssertTopicSaved(home, thread, "first", updated, created: true);
}

async Task VerifyCombinedReads(string home)
{
    string thread = MakeRollout(home);
    AssertTopics(await Query(home, thread, ["overview"]));
    string mainOnly = MakeRollout(home);
    AssertSaved(await Query(home, mainOnly, ["write", "--note", "main"], "Saved main"), "Saved main");
    AssertRead(await Query(home, mainOnly, ["overview"]), "No topic notes.\n\nSaved main");
    string first = Topic("First topic", "目录\r\n\r\n", newline: "\r\n");
    string second = Topic("Second topic", "No final newline.");
    await AssertTopicSaved(home, thread, "first", first, created: true);
    await AssertTopicSaved(home, thread, "second", second, created: true);
    string directory = await Query(home, thread, ["topics"]);
    AssertRead(await Query(home, thread, ["overview"]), directory);
    AssertRead(await Query(home, thread, ["read", "--note=first", "--note", "main"]),
        $"## Note `first`\n\n{first}\n\n## Note `main`\n\n");

    const string Main = "# Checkpoint\r\nNext step.";
    AssertSaved(await Query(home, thread, ["write", "--note", "main"], Main), Main);
    AssertRead(await Query(home, thread, ["overview"]), directory + "\n" + Main);
    using var database = OpenMemoryDatabase(home);
    using var sql = database.CreateCommand();
    sql.Parameters.AddWithValue("$thread", thread);
    sql.CommandText = """
        SELECT (SELECT last_read_us FROM memory_reads WHERE thread_id = $thread) > 0
           AND (SELECT COUNT(*) FROM topic_reads) = 1
           AND (SELECT note_id FROM topic_reads) = 'first'
        """;
    Require(sql.ExecuteScalar() is 1L, "Overview should record the saved main note without marking listed topics read.");
    sql.CommandText = """
        UPDATE memory_reads SET last_read_us = 1 WHERE thread_id = $thread;
        UPDATE topic_reads SET last_read_us = 1 WHERE thread_id = $thread;
        """;
    Require(sql.ExecuteNonQuery() == 2, "Could not reset the main and first topic read times.");

    CliResult partial = await Invoke(home, thread,
        ["read", "--note=second", "--note", "missing", "--note", "main", "--note=Bad", "--note", "first"], stdin: null);
    Require(partial.ExitCode == 1 &&
        partial.Stderr.Contains("Failed [note_not_found]", StringComparison.Ordinal) &&
        partial.Stderr.Contains("missing", StringComparison.Ordinal) &&
        partial.Stderr.Contains("Failed [invalid_note_id]", StringComparison.Ordinal),
        $"Expected errors for both failed selectors, got exit {partial.ExitCode}: {partial.Stderr}");
    AssertRead(partial.Stdout, $"## Note `second`\n\n{second}\n\n## Note `main`\n\n{Main}\n\n## Note `first`\n\n{first}");
    sql.CommandText = """
        SELECT (SELECT last_read_us FROM memory_reads WHERE thread_id = $thread) > 1
           AND (SELECT COUNT(*) FROM topic_reads WHERE thread_id = $thread AND note_id IN ('first', 'second')
                AND last_read_us > 1) = 2
        """;
    Require(sql.ExecuteScalar() is 1L, "A partial read must record every successfully delivered note.");

    AssertRead(await Query(home, thread, ["read", "--note", "second", "--note=first", "--note=second"]),
        $"## Note `second`\n\n{second}\n\n## Note `first`\n\n{first}\n\n## Note `second`\n\n{second}");
    CliResult missing = await Invoke(home, thread,
        ["read", "--thread", mainOnly, "--note", "missing", "--note", "absent", "--note", "missing"], stdin: null);
    Require(missing.ExitCode == 1 && missing.Stdout.Length == 0 &&
        missing.Stderr == $"Failed [note_not_found]: Missing 'missing', 'absent'. Run memory topics --thread {mainOnly}.\n",
        $"Missing IDs should be listed once in request order with one lookup hint: {missing.Stderr}");

    string[] ids = Enumerable.Range(0, 8).Select(i => new string('x', 63) + i).ToArray();
    string missingMessage = $"Missing '{string.Join("', '", ids)}'. Run memory topics.";
    CliResult many = await Invoke(home, thread,
        ["read", "--note", "main", .. ids.Select(id => $"--note={id}")], stdin: null);
    Require(many.ExitCode == 1 && many.Stdout == $"## Note `main`\n\n{Main}" &&
        many.Stderr == $"Failed [note_not_found]: {missingMessage[..400]}…\n",
        $"Missing topic errors should use the standard 400-character limit: {many.Stderr}");
}

async Task VerifyTopicGuidance(string home)
{
    string thread = MakeRollout(home);
    string descriptionAtThreshold = string.Concat(Enumerable.Repeat("\U0001F680", 120));
    string atThreshold = Topic(descriptionAtThreshold, "");
    atThreshold += new string('x', NoticeThreshold - Encoding.UTF8.GetByteCount(atThreshold));
    await AssertTopicSaved(home, thread, "at-threshold", atThreshold, created: true);
    AssertTopics(await Query(home, thread, ["topics"]), ("at-threshold", descriptionAtThreshold));

    const string MediumDescription = "Medium note";
    const string LargeDescription = "Large note";
    const string UrgentDescription = "Urgent note";
    string medium = Topic(MediumDescription, new string('x', 22_000));
    string large = Topic(LargeDescription, new string('界', 8_000));
    large += new string('x', UrgentThreshold - Encoding.UTF8.GetByteCount(large));
    string urgent = Topic(UrgentDescription, new string('x', 27_000));
    await AssertTopicSaved(home, thread, "a-medium", medium, created: true);
    await AssertTopicSaved(home, thread, "z-large", large, created: true);
    await AssertTopicSaved(home, thread, "urgent", urgent, created: true);

    string longDescription = descriptionAtThreshold + "界";
    string longDescriptionNote = Topic(longDescription, "Short body");
    CliResult described = await Invoke(home, thread, ["write", "--note", "long-description"], longDescriptionNote);
    string warning = described.Stderr.TrimEnd('\r', '\n');
    Require(described.ExitCode == 0 && warning.StartsWith(
        "Warning [topic_description]: Topic 'long-description' has 121 description characters.", StringComparison.Ordinal) &&
        !warning.Contains('\n') && !warning.Contains('\r'),
        $"Expected a description warning based on decoded Unicode characters, got exit {described.ExitCode}: {described.Stderr}");
    AssertSaved(described.Stdout, longDescriptionNote, id: "long-description", action: "created");
    AssertRead(await Query(home, thread, ["read", "--note", "long-description"]), longDescriptionNote);

    string[] warnings = await ReadTopicWarnings(home, thread, ("a-medium", MediumDescription), ("at-threshold", descriptionAtThreshold),
        ("long-description", longDescription), ("urgent", UrgentDescription), ("z-large", LargeDescription));
    string urgentItem = FormattableString.Invariant($"- 'urgent' ({Encoding.UTF8.GetByteCount(urgent) / 1024m:F2} KiB)");
    string largeItem = FormattableString.Invariant($"- 'z-large' ({Encoding.UTF8.GetByteCount(large) / 1024m:F2} KiB)");
    string mediumItem = FormattableString.Invariant($"- 'a-medium' ({Encoding.UTF8.GetByteCount(medium) / 1024m:F2} KiB)");
    string[] sizeWarnings =
    [
        $"Warning [note_size]: Topic notes over 26 KiB. {UrgentCompactionRequirement}", urgentItem,
        $"Warning [note_size]: Topic notes over 20 KiB. {CompactionRequirement}", largeItem, mediumItem,
    ];
    Require(warnings.Length == sizeWarnings.Length + 2 && warnings.Take(sizeWarnings.Length).SequenceEqual(sizeWarnings) &&
        warnings[^2].StartsWith("Warning [topic_description]:", StringComparison.Ordinal) &&
        warnings[^1] == "- 'long-description' (121 characters)",
        $"Expected urgent topics first, then other oversized topics in descending byte order, then the long description: {string.Join('\n', warnings)}");

    string main = new string('x', NoticeThreshold + 1);
    await AssertNoteWritten(home, thread, "main", main, main, "saved");
    CliResult overview = await Invoke(home, thread, ["overview"], stdin: null);
    Require(overview.ExitCode == 0 && overview.Stdout.EndsWith("\n\n" + main, StringComparison.Ordinal) &&
        overview.Stderr.Contains(string.Join('\n', warnings), StringComparison.Ordinal) &&
        overview.Stderr.Contains("Warning [note_size]: Note 'main'", StringComparison.Ordinal),
        $"Overview should retain directory and main warnings: {overview.Stderr}");
    CliResult batch = await Invoke(home, thread, ["read", "--note", "urgent", "--note", "a-medium"], stdin: null);
    Require(batch.ExitCode == 0 && batch.Stderr.Contains("Warning [note_size]: Note 'urgent'", StringComparison.Ordinal) &&
        batch.Stderr.Contains("Warning [note_size]: Note 'a-medium'", StringComparison.Ordinal),
        $"Each large note should retain its size warning in a batch: {batch.Stderr}");
    AssertRead(batch.Stdout, $"## Note `urgent`\n\n{urgent}\n\n## Note `a-medium`\n\n{medium}");
}

async Task VerifyLegacyMain(string home)
{
    string parent = MakeRollout(home);
    string child = MakeRollout(home, parent, "2026-01-02T00:00:00Z");
    string legacyMiddle = MakeRollout(home, parent, "2026-01-02T00:00:00Z");
    string legacyGrandchild = MakeRollout(home, legacyMiddle, "2026-01-02T12:00:00Z");
    const long Previous = 1_767_225_600_000_000; // 2026-01-01T00:00:00Z
    const long Current = 1_767_398_400_000_000; // 2026-01-03T00:00:00Z
    using var database = OpenMemoryDatabase(home);
    using var sql = database.CreateCommand();
    sql.CommandText = """
        CREATE TABLE handoffs (thread_id TEXT, window TEXT, summary TEXT, saved_at TEXT);
        CREATE TABLE handoff_history (revision INTEGER PRIMARY KEY, thread_id TEXT, window TEXT, summary TEXT, saved_at TEXT);
        CREATE TABLE memory_revisions (revision INTEGER PRIMARY KEY AUTOINCREMENT,
            thread_id TEXT NOT NULL, summary TEXT, updated_us INTEGER NOT NULL, effective_us INTEGER NOT NULL);
        CREATE TABLE memory_reads (thread_id TEXT PRIMARY KEY NOT NULL, last_read_us INTEGER NOT NULL);
        INSERT INTO memory_revisions (thread_id, summary, updated_us, effective_us) VALUES
            ($thread, 'Legacy main before fork', $previous, $previous),
            ($thread, 'Legacy current main', $current, $current);
        INSERT INTO handoffs (thread_id, window, summary, saved_at)
            VALUES ($middle, 'legacy', 'Legacy main after the next fork', '2026-01-04T00:00:00Z');
        INSERT INTO memory_reads (thread_id, last_read_us) VALUES ($thread, $current);
        PRAGMA user_version = 1;
        """;
    sql.Parameters.AddWithValue("$thread", parent);
    sql.Parameters.AddWithValue("$middle", legacyMiddle);
    sql.Parameters.AddWithValue("$previous", Previous);
    sql.Parameters.AddWithValue("$current", Current);
    sql.ExecuteNonQuery();

    AssertTopics(await Query(home, parent, ["topics"]));
    await AssertTopicSaved(home, parent, "first", Topic("Additional topic after upgrade", "# New"), created: true);
    sql.CommandText = "SELECT last_read_us FROM memory_reads WHERE thread_id = $thread";
    Require(sql.ExecuteScalar() is long lastRead && lastRead == Current, "Topic operations lost or advanced the main note's read timestamp.");
    AssertRead(await Query(home, parent, ["read", "--note", "main"]), "Legacy current main");
    AssertRead(await Query(home, child, ["read", "--note", "main"]), "Legacy main before fork");
    AssertTopics(await Query(home, child, ["topics"]));
    AssertRead(await Query(home, legacyGrandchild, ["read", "--note", "main"]), "Legacy main before fork");
    AssertRead(await Query(home, legacyMiddle, ["read", "--note", "main"]), "Legacy main after the next fork");
}

async Task VerifyTopicFork(string home)
{
    string parent = MakeRollout(home);
    const string First = "Before the fork";
    const string Second = "After the fork";
    string first = Topic(First, "Parent's original Markdown");
    string second = Topic(Second, "Parent's updated Markdown");
    await AssertTopicSaved(home, parent, "forked", first, created: true);
    string earlyBirth = DateTime.UtcNow.ToString("O");
    string early = MakeRollout(home, parent, earlyBirth);
    AssertTopics(await Query(home, early, ["topics"]), ("forked", First));

    await AssertTopicSaved(home, parent, "forked", second, created: false);
    const string Unrelated = "Added after both forks";
    string unrelated = Topic(Unrelated, "Another topic");
    await AssertTopicSaved(home, parent, "unrelated", unrelated, created: true);
    string newer = MakeRollout(home, parent, DateTime.UtcNow.ToString("O"));
    AssertTopics(await Query(home, parent, ["topics"]), ("forked", Second), ("unrelated", Unrelated));
    await Query(home, parent, ["delete", "forked"]);

    AssertTopics(await Query(home, parent, ["topics"]), ("unrelated", Unrelated));
    await AssertMemoryError(home, parent, ["read", "--note", "forked"], "note_not_found");
    AssertTopics(await Query(home, early, ["topics"]), ("forked", First));
    AssertRead(await Query(home, early, ["read", "--note", "forked"]), first);
    // This fork's birth precedes archival, but its original rollout was not available yet.
    string late = MakeRollout(home, parent, earlyBirth);
    AssertTopics(await Query(home, late, ["topics"]), ("forked", First));
    AssertRead(await Query(home, late, ["read", "--note", "forked"]), first);
    AssertTopics(await Query(home, newer, ["topics"]), ("forked", Second), ("unrelated", Unrelated));
    AssertRead(await Query(home, newer, ["read", "--note", "forked"]), second);

    using var database = OpenMemoryDatabase(home);
    using var sql = database.CreateCommand();
    sql.CommandText = "SELECT COUNT(*) FROM topic_revisions WHERE thread_id = $parent AND note_id = 'forked' AND archived = 0";
    sql.Parameters.AddWithValue("$parent", parent);
    Require(sql.ExecuteScalar() is 2L, "Archiving the source topic must retain its earlier revisions.");
    sql.CommandText = "SELECT updated_us FROM topic_revisions WHERE thread_id = $parent AND note_id = 'forked' AND archived = 1";
    long archivedUs = (long)(sql.ExecuteScalar() ?? throw new InvalidOperationException("The topic archive event is missing."));
    long archiveMs = archivedUs / 1_000;
    string sameMillisecond = MakeRollout(home, parent, DateTimeOffset.FromUnixTimeMilliseconds(archiveMs).ToString("O"));
    AssertRead(await Query(home, sameMillisecond, ["read", "--note", "forked"]), second);

    string gapBirth = DateTimeOffset.FromUnixTimeMilliseconds(archiveMs + 1).ToString("O");
    string afterArchive = MakeRollout(home, parent, gapBirth);
    AssertTopics(await Query(home, afterArchive, ["topics"]), ("unrelated", Unrelated));
    await AssertMemoryError(home, afterArchive, ["read", "--note", "forked"], "note_not_found");

    const string Recreated = "Recreated after archival";
    string recreated = Topic(Recreated, "New Markdown under the same topic ID");
    await AssertTopicSaved(home, parent, "forked", recreated, created: true);
    string lateFromGap = MakeRollout(home, parent, gapBirth);
    AssertTopics(await Query(home, lateFromGap, ["topics"]), ("unrelated", Unrelated));
    await AssertMemoryError(home, lateFromGap, ["read", "--note", "forked"], "note_not_found");
    string lateFromBeforeArchive = MakeRollout(home, parent, earlyBirth);
    AssertTopics(await Query(home, lateFromBeforeArchive, ["topics"]), ("forked", First));
    AssertRead(await Query(home, lateFromBeforeArchive, ["read", "--note", "forked"]), first);
    AssertRead(await Query(home, early, ["read", "--note", "forked"]), first);
    string afterRecreation = MakeRollout(home, parent, DateTime.UtcNow.ToString("O"));
    AssertTopics(await Query(home, afterRecreation, ["topics"]), ("forked", Recreated), ("unrelated", Unrelated));
    AssertRead(await Query(home, afterRecreation, ["read", "--note", "forked"]), recreated);
    await Query(home, parent, ["delete", "forked"]);

    foreach (var (field, value, invalidRollout) in new (string, JsonNode, bool)[]
    {
        ("forked_from_id", JsonValue.Create(123), true),
        ("forked_from_id", JsonValue.Create("invalid UUID"), false),
        ("history_base", new JsonObject { ["thread_id"] = parent }, false),
        ("history_base", new JsonObject(), false),
        ("history_base", new JsonObject { ["thread_id"] = 123 }, false),
    })
    {
        string malformed = MakeRollout(home, parent, DateTime.UtcNow.ToString("O"));
        string path = Path.Combine(home, "sessions", $"rollout-2026-01-01T00-00-00-{malformed}.jsonl");
        string verified = File.ReadAllText(path);
        var damaged = JsonNode.Parse(verified)!;
        var payload = damaged["payload"]!.AsObject();
        payload.Remove("forked_from_id");
        payload[field] = value;
        File.WriteAllText(path, damaged.ToJsonString() + '\n');

        const string OwnNote = "Local note while fork metadata was malformed";
        if (invalidRollout)
        {
            await AssertMemoryError(home, malformed, ["topics"], "invalid_rollout");
            await AssertMemoryError(home, malformed, ["write", "--note", "main"], "invalid_rollout", stdin: OwnNote);
        }
        else
        {
            CliResult topicsError = await Invoke(home, malformed, ["topics"], stdin: null);
            Require(topicsError.ExitCode == 1 && topicsError.Stdout.Length == 0
                && topicsError.Stderr.StartsWith("Failed [invalid_input]: cannot inherit thread note:", StringComparison.Ordinal),
                $"Malformed {field} must make inheritance unavailable: {topicsError.Stderr}");
            string localSave = await Query(home, malformed, ["write", "--note", "main"], stdin: OwnNote);
            AssertSaved(localSave, OwnNote, inheritance: $"cannot inherit thread note: Invalid fork parent for {malformed}.");
        }

        File.WriteAllText(path, verified);
        AssertRead(await Query(home, malformed, ["read", "--note", "main"]), invalidRollout ? "" : OwnNote);
        AssertTopics(await Query(home, malformed, ["topics"]), ("unrelated", Unrelated));
        AssertRead(await Query(home, malformed, ["read", "--note", "unrelated"]), unrelated);
    }

    const string InheritedMain = "Source main at the middle fork's birth.";
    AssertSaved(await Query(home, parent, ["write", "--note", "main"], stdin: InheritedMain), InheritedMain);
    string uncertain = MakeRollout(home, parent, DateTime.UtcNow.ToString("O"));
    string earlyBirthInMiddle = DateTime.UtcNow.ToString("O");
    string earlyFromMiddle = MakeRollout(home, uncertain, earlyBirthInMiddle);
    string earlyAttached = MakeRollout(home, uncertain, earlyBirthInMiddle);
    string attachedPath = Path.Combine(home, "sessions", $"rollout-2026-01-01T00-00-00-{earlyAttached}.jsonl");
    var attachedHeader = JsonNode.Parse(File.ReadAllText(attachedPath))!;
    attachedHeader["payload"]!["attached_thread"] = true;
    File.WriteAllText(attachedPath, attachedHeader.ToJsonString() + '\n');
    string originalPath = Path.Combine(home, "sessions", $"rollout-2026-01-01T00-00-00-{uncertain}.jsonl");
    string revertPath = Path.ChangeExtension(originalPath, null) + $"_{Guid.NewGuid():D}.jsonl";
    File.Move(originalPath, revertPath);
    const string FallbackNote = "Main note written while the original fork rollout was unavailable.";
    string fallback = await Query(home, uncertain, ["write", "--note", "main"], stdin: FallbackNote);
    AssertSaved(fallback, FallbackNote,
        inheritance: $"cannot inherit thread note: Original rollout required for fork creation time of {uncertain}.");
    const string OwnMain = "Main note updated before the original fork rollout was restored.";
    await Query(home, uncertain, ["write", "--note", "main"], stdin: OwnMain);
    AssertRead(await Query(home, uncertain, ["read", "--note", "main"]), OwnMain);
    CliResult overview = await Invoke(home, uncertain, ["overview"], stdin: null);
    Require(overview.ExitCode == 1 && overview.Stdout == OwnMain &&
        overview.Stderr.Contains("Failed [invalid_input]", StringComparison.Ordinal) &&
        overview.Stderr.Contains("cannot inherit thread note:", StringComparison.Ordinal),
        $"Overview should return the local main note and report unavailable topics: {overview.Stderr}");
    string lateFromMiddle = MakeRollout(home, uncertain, DateTime.UtcNow.ToString("O"));

    sql.Parameters.Clear();
    sql.CommandText = "SELECT COUNT(*) FROM topic_fork_initializations WHERE thread_id = $uncertain";
    sql.Parameters.AddWithValue("$uncertain", uncertain);
    Require(sql.ExecuteScalar() is 0L, "The fallback main writes incorrectly marked the fork topics initialized.");

    string laterUnrelated = Topic("Updated after the uncertain fork", "The source revision is newer than the fork.");
    const string LaterSourceMain = "A later source edit must stay out of the restored birth revision.";
    AssertSaved(await Query(home, parent, ["write", "--note", "main"], stdin: LaterSourceMain), LaterSourceMain);
    await AssertTopicSaved(home, parent, "unrelated", laterUnrelated, created: false);
    await Query(home, parent, ["delete", "unrelated"]);
    AssertTopics(await Query(home, parent, ["topics"]));
    await AssertMemoryError(home, parent, ["read", "--note", "unrelated"], "note_not_found");

    File.Move(revertPath, originalPath);
    AssertRead(await Query(home, earlyAttached, ["read", "--note", "main"]), InheritedMain);
    AssertTopics(await Query(home, earlyAttached, ["topics"]));
    AssertRead(await Query(home, earlyFromMiddle, ["read", "--note", "main"]), InheritedMain);
    AssertRead(await Query(home, earlyFromMiddle, ["read", "--note", "unrelated"]), unrelated);
    AssertRead(await Query(home, lateFromMiddle, ["read", "--note", "main"]), OwnMain);
    AssertRead(await Query(home, lateFromMiddle, ["read", "--note", "unrelated"]), unrelated);
    AssertRead(await Query(home, uncertain, ["read", "--note", "main"]), OwnMain);
    AssertTopics(await Query(home, uncertain, ["topics"]), ("unrelated", Unrelated));
    AssertRead(await Query(home, uncertain, ["read", "--note", "unrelated"]), unrelated);
    Require(sql.ExecuteScalar() is 1L, "The recovered fork did not persist its completed topic snapshot marker.");

    // Reproduce the persisted old state: topics were copied, the middle fork has
    // only later explicit main writes, and an early descendant already copied NULL.
    sql.Parameters.AddWithValue("$baseline", InheritedMain);
    sql.Parameters.AddWithValue("$early", earlyFromMiddle);
    sql.CommandText = """
        DELETE FROM memory_revisions WHERE thread_id = $uncertain AND summary = $baseline;
        UPDATE memory_revisions SET summary = NULL, updated_us = effective_us WHERE thread_id = $early;
        """;
    Require(sql.ExecuteNonQuery() == 2, "Could not reconstruct the two pre-fix main timelines.");
    string pendingFromMiddle = MakeRollout(home, uncertain, earlyBirthInMiddle);
    using (File.Open(originalPath, FileMode.Open, FileAccess.Read, FileShare.None))
        await AssertMemoryError(home, pendingFromMiddle, ["read", "--note", "main"], "invalid_input");
    AssertRead(await Query(home, pendingFromMiddle, ["read", "--note", "main"]), InheritedMain);
    AssertRead(await Query(home, earlyFromMiddle, ["read", "--note", "main"]), "");
    AssertRead(await Query(home, uncertain, ["read", "--note", "main"]), OwnMain);
    sql.CommandText = "SELECT COUNT(*) FROM topic_revisions WHERE thread_id = $uncertain AND note_id = 'unrelated'";
    Require(sql.ExecuteScalar() is 1L, "Repairing a main baseline copied the topic snapshot twice.");

    string laterWriter = MakeRollout(home);
    string fromEmptyRoot = MakeRollout(home, laterWriter, DateTime.UtcNow.ToString("O"));
    AssertSaved(await Query(home, laterWriter, ["write", "--note", "main"], stdin: OwnMain), OwnMain);
    string rootPath = Path.Combine(home, "sessions", $"rollout-2026-01-01T00-00-00-{laterWriter}.jsonl");
    File.Delete(rootPath);
    AssertRead(await Query(home, fromEmptyRoot, ["read", "--note", "main"]), "");
}

async Task VerifyLockedFork(string home)
{
    string parent = MakeRollout(home);
    const string BirthDescription = "Original description at fork creation";
    string beforeFork = Topic(BirthDescription, "Original Markdown at fork creation");
    await AssertTopicSaved(home, parent, "locked", beforeFork, created: true);
    string child = MakeRollout(home, parent, DateTime.UtcNow.ToString("O"));
    string originalPath = Path.Combine(home, "sessions", $"rollout-2026-01-01T00-00-00-{child}.jsonl");
    string afterFork = Topic("Updated after fork creation", "Current parent Markdown");
    await AssertTopicSaved(home, parent, "locked", afterFork, created: false);

    using (File.Open(originalPath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        await Query(home, parent, ["delete", "locked"]);
        AssertTopics(await Query(home, parent, ["topics"]));
        await AssertMemoryError(home, parent, ["read", "--note", "locked"], "note_not_found");
    }

    AssertTopics(await Query(home, child, ["topics"]), ("locked", BirthDescription));
    AssertRead(await Query(home, child, ["read", "--note", "locked"]), beforeFork);
}

static SqliteConnection OpenMemoryDatabase(string home)
{
    string folder = Directory.CreateDirectory(Path.Combine(home, "state", "plugins", "thread-memory")).FullName;
    var database = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(folder, "handoff.sqlite3"),
        Pooling = false,
    }.ToString());
    database.Open();
    return database;
}

static string Topic(string description, string body, string newline = "\n") =>
    string.Join(newline, "---", $"description: {JsonSerializer.Serialize(description)}", "---", "", body);

async Task<string[]> ReadTopicWarnings(string home, string thread, params (string Id, string Description)[] expected)
{
    CliResult result = await Invoke(home, thread, ["topics"], stdin: null);
    Require(result.ExitCode == 0, $"Expected the topic directory to succeed, got exit {result.ExitCode}: {result.Stderr}");
    AssertTopics(result.Stdout, expected);
    return result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

static void AssertTopics(string markdown, params (string Id, string Description)[] expected)
{
    string body = expected.Length == 0
        ? "No topic notes.\n"
        : "## Topic notes\n\n" + string.Concat(expected.Select(topic => $"- `{topic.Id}` — {topic.Description}\n"));
    Require(markdown == body,
        "The topic directory did not return the expected Markdown with a single trailing newline.");
}

Task AssertTopicSaved(string home, string thread, string id, string markdown, bool created, bool bom = false) =>
    AssertNoteWritten(home, thread, id, bom ? $"\uFEFF{markdown}" : markdown, markdown, created ? "created" : "updated");

async Task AssertNoteWritten(string home, string thread, string id, string input, string expected, string action)
{
    CliResult result = await Invoke(home, thread, ["write", "--note", id], input);
    AssertNoteSizeWarning(result, id, expected);
    AssertSaved(result.Stdout, expected, id: id, action: action);
}

async Task AssertNoteRead(string home, string thread, string id, string expected)
{
    CliResult result = await Invoke(home, thread, ["read", "--note", id], stdin: null);
    AssertNoteSizeWarning(result, id, expected, leadingLineFeed: !expected.EndsWith('\n'));
    AssertRead(result.Stdout, expected);
}

async Task AssertOversizedWrite(string home, string thread, string id, string input)
{
    CliResult result = await Invoke(home, thread, ["write", "--note", id], input);
    int bytes = Encoding.UTF8.GetByteCount(input);
    string reportedSize = FormattableString.Invariant($"{bytes / 1024m:F2} KiB");
    string error = result.Stderr.TrimEnd('\r', '\n');
    Require(result.ExitCode == 1 && result.Stdout.Length == 0 &&
        error.StartsWith("Failed [note_too_large]: ", StringComparison.Ordinal) &&
        error.Contains(reportedSize, StringComparison.Ordinal) && error.Contains("32 KiB", StringComparison.Ordinal) &&
        !error.Contains('\n') && !error.Contains('\r'),
        $"Expected a note_too_large error for '{id}' at {reportedSize}, got exit {result.ExitCode}: {result.Stderr}");
}

async Task AssertMemoryError(string home, string thread, string[] arguments, string code, int status = 1, string? stdin = null)
{
    CliResult error = await Invoke(home, thread, arguments, stdin);
    Require(error.ExitCode == status && error.Stdout.Length == 0 &&
        error.Stderr.StartsWith($"Failed [{code}]: ", StringComparison.Ordinal),
        $"memory {string.Join(' ', arguments)} should fail with {code}, got exit {error.ExitCode}: {error.Stderr}");
}

string NewHome(string name)
{
    string home = Path.Combine(sandbox, $"Codex \u6d4b\u8bd5 {name}");
    Directory.CreateDirectory(Path.Combine(home, "sessions"));
    return home;
}

static string MakeRollout(string home, string? parent = null, string timestamp = "2026-01-01T00:00:00Z",
    string? spawnParent = null)
{
    string id = Guid.NewGuid().ToString();
    var header = new JsonObject
    {
        ["id"] = id, ["session_id"] = id, ["source"] = "vscode", ["timestamp"] = timestamp,
    };
    if (parent is not null)
        header["forked_from_id"] = parent;
    if (spawnParent is not null)
    {
        header["parent_thread_id"] = spawnParent;
        header["source"] = JsonSerializer.SerializeToNode(new
        {
            subagent = new { thread_spawn = new { parent_thread_id = spawnParent } },
        });
        if (parent is not null)
            header["subagent_history_start_ordinal"] = 1;
    }
    string path = Path.Combine(home, "sessions", $"rollout-2026-01-01T00-00-00-{id}.jsonl");
    File.WriteAllText(path, new JsonObject { ["type"] = "session_meta", ["payload"] = header }.ToJsonString() + '\n');
    return id;
}

static void AssertRead(string result, string expected) =>
    Require(result == expected, "The read did not return exactly the selected thread's saved Markdown.");

static void AssertSaved(string result, string expected, string id = "main", string action = "saved",
    string? inheritance = null)
{
    int expectedBytes = Encoding.UTF8.GetByteCount(expected);
    string receipt = FormattableString.Invariant($"Note '{id}' {action}. Stored size: {expectedBytes / 1024m:F2} KiB.");
    if (inheritance is not null)
        receipt += $" Note inheritance was unavailable: {inheritance}";
    Require(result == receipt + '\n', $"Unexpected single-line save receipt for note '{id}': {result}");
}

static void AssertNoteSizeWarning(CliResult result, string id, string expected, bool leadingLineFeed = false)
{
    Require(result.ExitCode == 0, $"Expected success for note '{id}', got exit {result.ExitCode}: {result.Stderr}");
    int bytes = Encoding.UTF8.GetByteCount(expected);
    if (bytes <= NoticeThreshold)
    {
        Require(result.Stderr.Length == 0, $"Note '{id}' is within the guidance threshold: {result.Stderr}");
        return;
    }

    string separator = leadingLineFeed ? "\n" : "";
    string requirement = bytes > UrgentThreshold ? UrgentCompactionRequirement : CompactionRequirement;
    string warning = FormattableString.Invariant(
        $"{separator}Warning [note_size]: Note '{id}' is {bytes / 1024m:F2} KiB. {requirement}\n");
    Require(result.Stderr == warning,
        $"Expected a single size warning that requires compaction for note '{id}', got: {result.Stderr}");
}

async Task<string> Query(string home, string thread, string[] arguments, string? stdin = null)
{
    CliResult result = await Invoke(home, thread, arguments, stdin);
    Require(result.ExitCode == 0 && result.Stderr.Length == 0,
        $"memory {string.Join(' ', arguments)} expected quiet success, got exit {result.ExitCode}: {result.Stderr}");
    return result.Stdout;
}

async Task<CliResult> Invoke(string home, string thread, string[] arguments, string? stdin, byte[]? rawInput = null,
    bool closeStdout = false)
{
    var utf8 = new UTF8Encoding(false, true);
    var start = new ProcessStartInfo(cli)
    {
        WorkingDirectory = home, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardInputEncoding = utf8, StandardErrorEncoding = utf8,
    };
    start.ArgumentList.Add("memory");
    foreach (string argument in arguments)
        start.ArgumentList.Add(argument);
    start.Environment["CODEX_HOME"] = home;
    start.Environment["CODEX_SQLITE_HOME"] = home;
    start.Environment["CODEX_THREAD_ID"] = thread;
    using var process = Process.Start(start) ?? throw new InvalidOperationException("The CLI did not start.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var stdout = new MemoryStream();
    Task readStdout = Task.CompletedTask;
    if (closeStdout)
        process.StandardOutput.Close();
    else
        readStdout = process.StandardOutput.BaseStream.CopyToAsync(stdout);
    Task<string> stderr = process.StandardError.ReadToEndAsync();
    try
    {
        if (rawInput is not null)
            await process.StandardInput.BaseStream.WriteAsync(rawInput, timeout.Token);
        else if (stdin is not null)
            await process.StandardInput.WriteAsync(stdin.AsMemory(), timeout.Token);
        process.StandardInput.Close();
        await process.WaitForExitAsync(timeout.Token);
    }
    catch (OperationCanceledException) when (timeout.IsCancellationRequested)
    {
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
        throw new TimeoutException("The CLI exceeded the test timeout.");
    }
    await readStdout;
    return new CliResult(process.ExitCode, utf8.GetString(stdout.GetBuffer().AsSpan(0, (int)stdout.Length)), await stderr);
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static string PackagedCli([CallerFilePath] string source = "") =>
    Path.Combine(Path.GetDirectoryName(source)!, "..", "bin", "Thread-Memory.exe");

sealed record CliResult(int ExitCode, string Stdout, string Stderr);
