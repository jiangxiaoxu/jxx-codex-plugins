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
const int WritingLimitKiB = 26;
string sandbox = Directory.CreateTempSubdirectory("thread-memory-note-").FullName;
string scenario = "UTF-8 notes, CLI thread selection, and lazy fork isolation";

try
{
    SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    await VerifyFork(NewHome("fork"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "UTF-8 note limits and rejection of empty writes";
    await VerifyBounds(NewHome("bounds"));
    Console.WriteLine($"Passed {scenario}.");
    scenario = "other-note directory, explicit IDs, exact Markdown, and topic archival";
    await VerifyTopics(NewHome("topics"));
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

async Task VerifyBounds(string home)
{
    string thread = MakeRollout(home);
    const string Marker = "\n\n[Summary truncated]";
    const string Heading = "Goal\n";
    const string Multibyte = "\u754c";

    string noticeBody = new string('x', NoticeThreshold - Encoding.UTF8.GetByteCount(Heading + Multibyte));
    string atThreshold = Heading + noticeBody + Multibyte;
    AssertSaved(await Query(home, thread, ["write", "--note", "main"], stdin: atThreshold), atThreshold);
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), atThreshold);

    string aboveThresholdNote = atThreshold + "x";
    AssertSaved(await Query(home, thread, ["write", "--note", "main"], stdin: aboveThresholdNote), aboveThresholdNote);
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), aboveThresholdNote);

    string body = new string('x', Limit - Encoding.UTF8.GetByteCount(Heading + Multibyte)) + Multibyte;
    string atLimit = Heading + body;
    AssertSaved(await Query(home, thread, ["write", "--note", "main"], stdin: atLimit + "\r\n"), atLimit);
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), atLimit);

    string prefix = Heading + new string('x', Limit - Encoding.UTF8.GetByteCount(Heading + Marker) - 1);
    string saved = prefix + Marker;
    string written = await Query(home, thread, ["write", "--note", "main"], stdin: prefix + Multibyte + new string('x', 70_000));
    AssertSaved(written, saved, truncated: true);
    Require(Encoding.UTF8.GetByteCount(saved) == Limit - 1, "The fixture did not cross the limit inside a UTF-8 character.");
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), saved);

    const string FailurePrefix = "Failed [invalid_input]: ";
    CliResult error = await Invoke(home, thread, ["write", "--note", "main"], "\r\n \t\r\n");
    string failure = error.Stderr.TrimEnd('\r', '\n');
    Require(error.ExitCode == 1 && error.Stdout.Length == 0 && !failure.Contains('\n') &&
        failure.StartsWith(FailurePrefix, StringComparison.Ordinal) && failure.Length > FailurePrefix.Length,
        "An empty write did not return a single plain-text error with a reason on stderr.");
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), saved);
}

async Task VerifyTopics(string home)
{
    string thread = MakeRollout(home);
    string other = MakeRollout(home);
    string memoryHelp = (await Query(home, thread, ["--help"])).ReplaceLineEndings("\n");
    Require(memoryHelp.Contains("Thread-Memory memory topics\n", StringComparison.Ordinal) &&
        memoryHelp.Contains("Thread-Memory memory read --note main\n", StringComparison.Ordinal) &&
        memoryHelp.Contains("Thread-Memory memory read --note ID\n", StringComparison.Ordinal) &&
        memoryHelp.Contains("memory write --note ID", StringComparison.Ordinal),
        "Memory help should show how to find a topic ID and use it to read or replace that topic.");
    string help = await Query(home, thread, ["topics", "--help"]);
    Require(help.Contains("{id, description}", StringComparison.Ordinal) &&
        help.Contains("memory read --note ID", StringComparison.Ordinal) &&
        !help.Split('\n').Any(line => line.TrimStart().StartsWith("--note", StringComparison.Ordinal)),
        "Topics help should route to a topic read without presenting --note as a directory option.");
    AssertTopics(await Query(home, thread, ["topics"]));
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), "");
    await AssertMemoryError(home, thread, ["topics", "--note", "first"], "invalid_arguments", 2);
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
    string secondDescription = "Python workflow conversion " + new string('\u76ee', 512);
    string second = $"---\ndescription: \"{secondDescription}\"\n---\n\n## Nodes\n";
    await AssertTopicSaved(home, thread, "second", second, created: true);
    AssertRead(await Query(home, thread, ["read", "--note", "main"]), Main);
    string topics = await Query(home, thread, ["topics"]);
    AssertTopics(topics, ("first", FirstDescription), ("second", secondDescription));
    using var directory = JsonDocument.Parse(topics);
    string selectedId = directory.RootElement.EnumerateArray()
        .Single(topic => topic.GetProperty("description").GetString() == FirstDescription)
        .GetProperty("id").GetString()!;

    string replacement = Topic("Unexpected replacement", "Valid Markdown for either destination.");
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
    string updated = Topic(UpdatedDescription, "## Rules\nUpdate the existing topic.");
    await AssertTopicSaved(home, thread, selectedId, updated, created: false);
    AssertRead(await Query(home, thread, ["read", "--note", selectedId]), updated);
    AssertTopics(await Query(home, thread, ["topics"]), ("first", UpdatedDescription), ("second", secondDescription));
    string[] update = ["write", "--note", "first"];
    await AssertMemoryError(home, thread, update, "empty_note", stdin: " \r\n\t");
    await AssertMemoryError(home, thread, update, "invalid_description", stdin: "Topic without a description header");
    await AssertMemoryError(home, thread, update, "invalid_description", stdin: "---\ndescription: \"\\n\"\n---\nBody");
    await AssertMemoryError(home, thread, update, "invalid_description",
        stdin: "---\ndescription: \"First line\\nSecond line\"\n---\nBody");
    string boundary = updated + new string('x', Limit - Encoding.UTF8.GetByteCount(updated));
    await AssertTopicSaved(home, thread, "first", boundary, created: false, bom: true);
    await AssertMemoryError(home, thread, update, "note_too_large", stdin: boundary + "\n");
    await AssertMemoryError(home, thread, update, "note_too_large", stdin: boundary + new string('x', 70_000));
    AssertRead(await Query(home, thread, ["read", "--note", "first"]), boundary);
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
            Require(localSave.Contains("Note inheritance was unavailable:", StringComparison.Ordinal),
                $"A main note write with malformed {field} must use the inheritance fallback.");
        }

        File.WriteAllText(path, verified);
        AssertRead(await Query(home, malformed, ["read", "--note", "main"]), invalidRollout ? "" : OwnNote);
        AssertTopics(await Query(home, malformed, ["topics"]), ("unrelated", Unrelated));
        AssertRead(await Query(home, malformed, ["read", "--note", "unrelated"]), unrelated);
    }

    string uncertain = MakeRollout(home, parent, DateTime.UtcNow.ToString("O"));
    string originalPath = Path.Combine(home, "sessions", $"rollout-2026-01-01T00-00-00-{uncertain}.jsonl");
    string revertPath = Path.ChangeExtension(originalPath, null) + $"_{Guid.NewGuid():D}.jsonl";
    File.Move(originalPath, revertPath);
    string fallback = await Query(home, uncertain, ["write", "--note", "main"],
        stdin: "Main note written while the original fork rollout was unavailable.");
    Require(fallback.Contains("Note inheritance was unavailable:", StringComparison.Ordinal),
        "The fork did not write its main note through the unavailable-inheritance fallback.");
    const string OwnMain = "Main note updated before the original fork rollout was restored.";
    await Query(home, uncertain, ["write", "--note", "main"], stdin: OwnMain);
    AssertRead(await Query(home, uncertain, ["read", "--note", "main"]), OwnMain);

    sql.Parameters.Clear();
    sql.CommandText = "SELECT COUNT(*) FROM topic_fork_initializations WHERE thread_id = $uncertain";
    sql.Parameters.AddWithValue("$uncertain", uncertain);
    Require(sql.ExecuteScalar() is 0L, "The fallback main writes incorrectly marked the fork topics initialized.");

    string laterUnrelated = Topic("Updated after the uncertain fork", "The source revision is newer than the fork.");
    await AssertTopicSaved(home, parent, "unrelated", laterUnrelated, created: false);
    await Query(home, parent, ["delete", "unrelated"]);
    AssertTopics(await Query(home, parent, ["topics"]));
    await AssertMemoryError(home, parent, ["read", "--note", "unrelated"], "note_not_found");

    File.Move(revertPath, originalPath);
    AssertRead(await Query(home, uncertain, ["read", "--note", "main"]), OwnMain);
    AssertTopics(await Query(home, uncertain, ["topics"]), ("unrelated", Unrelated));
    AssertRead(await Query(home, uncertain, ["read", "--note", "unrelated"]), unrelated);
    Require(sql.ExecuteScalar() is 1L, "The recovered fork did not persist its completed topic snapshot marker.");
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

static void AssertTopics(string json, params (string Id, string Description)[] expected)
{
    using var document = JsonDocument.Parse(json);
    JsonElement[] entries = document.RootElement.EnumerateArray().ToArray();
    Require(entries.All(item => item.EnumerateObject().Count() == 2), "The topic directory must contain only IDs and descriptions.");
    Require(entries.Select(item => (item.GetProperty("id").GetString()!, item.GetProperty("description").GetString()!))
        .OrderBy(item => item.Item1, StringComparer.Ordinal).SequenceEqual(expected.OrderBy(item => item.Id, StringComparer.Ordinal)),
        "The topic directory did not return the expected IDs and descriptions.");
}

async Task AssertTopicSaved(string home, string thread, string id, string markdown, bool created, bool bom = false)
{
    string result = await Query(home, thread, ["write", "--note", id], stdin: bom ? $"\uFEFF{markdown}" : markdown);
    string action = $"{(created ? "Created" : "Updated")} topic note: {id}.";
    AssertSaved(result, markdown, action: action);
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

static string MakeRollout(string home, string? parent = null, string timestamp = "2026-01-01T00:00:00Z")
{
    string id = Guid.NewGuid().ToString();
    var header = new JsonObject
    {
        ["id"] = id, ["session_id"] = id, ["source"] = "vscode", ["timestamp"] = timestamp,
    };
    if (parent is not null)
        header["forked_from_id"] = parent;
    string path = Path.Combine(home, "sessions", $"rollout-2026-01-01T00-00-00-{id}.jsonl");
    File.WriteAllText(path, new JsonObject { ["type"] = "session_meta", ["payload"] = header }.ToJsonString() + '\n');
    return id;
}

static void AssertRead(string result, string expected) =>
    Require(result == expected, "The read did not return exactly the selected thread's saved Markdown.");

static void AssertSaved(string result, string expected, bool truncated = false, string action = "Note saved.")
{
    using var lines = new StringReader(result);
    int expectedBytes = Encoding.UTF8.GetByteCount(expected);
    Require(lines.ReadLine() == FormattableString.Invariant($"{action} Total size: {expectedBytes:N0} UTF-8 bytes."),
        "The receipt must start with the complete saved Markdown's UTF-8 byte count.");
    if (expectedBytes > NoticeThreshold)
        Require(lines.ReadLine() is { } notice && notice.Contains($"{NoticeThreshold / 1024} KiB", StringComparison.Ordinal)
            && notice.Contains($"{WritingLimitKiB} KiB", StringComparison.Ordinal),
            "The receipt omitted the note size guidance above the notice threshold.");
    if (truncated)
        Require(lines.ReadLine() == "The note was truncated to the save limit.", "The receipt did not report truncation.");
    Require(lines.ReadLine() is null, "The receipt contains unexpected lines.");
}

async Task<string> Query(string home, string thread, string[] arguments, string? stdin = null)
{
    CliResult result = await Invoke(home, thread, arguments, stdin);
    Require(result.ExitCode == 0 && result.Stderr.Length == 0, $"memory {string.Join(' ', arguments)} failed with exit {result.ExitCode}: {result.Stderr}");
    return result.Stdout;
}

async Task<CliResult> Invoke(string home, string thread, string[] arguments, string? stdin)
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
    Task readStdout = process.StandardOutput.BaseStream.CopyToAsync(stdout);
    Task<string> stderr = process.StandardError.ReadToEndAsync();
    try
    {
        if (stdin is not null)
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
