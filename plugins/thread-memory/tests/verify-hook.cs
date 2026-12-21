#:property PublishAot=false

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

if (args.Length > 1)
{
    Console.Error.WriteLine("Usage: dotnet run --file verify-hook.cs -- [Thread-Memory.exe]");
    return 2;
}

string plugin = PluginDirectory();
string cli = Path.GetFullPath(args.FirstOrDefault() ?? Environment.GetEnvironmentVariable("THREAD_MEMORY_TEST_CLI_EXE")
    ?? Path.Combine(plugin, "bin", "Thread-Memory.exe"));
if (!File.Exists(cli))
{
    Console.Error.WriteLine("Thread-Memory.exe was not found. Build the Native AOT CLI or pass its path.");
    return 2;
}

var utf8 = new UTF8Encoding(false, true);
string home = Directory.CreateTempSubdirectory("thread-memory-hook-").FullName;
var json = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
string session = Guid.NewGuid().ToString();
string window = Guid.NewGuid().ToString();
string turn = Guid.NewGuid().ToString();

try
{
    SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    Directory.CreateDirectory(Path.Combine(home, "sessions"));
    string registeredCommand = VerifyRegistration();
    string path = Rollout(session, window);
    string request = Request(path);
    await Silent(request, "a window without usage");
    Usage(path, 3, 80_000, 90_000);
    await Silent(request, "the first observation");
    Usage(path, 4, 99_000, 100_000);
    Age(session, window, 80_000, seconds: 150);
    await Silent(request, "20,000 tokens before three minutes");
    Age(session, window, 80_000);
    await VerifyInvalidInputs(path);

    // A notification must be claimed once, even when several tools finish together.
    string[] responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Invoke(request)));
    var messages = responses.Where(response => response.Length > 0).ToArray();
    Require(messages.Length == 1, $"Expected one concurrent notification. Got {messages.Length}.");
    VerifyUsage(messages[0], "100,000", "25.0", "300,000");
    Usage(path, 5, 119_000, 120_000);
    await Silent(request, "another qualifying growth during the cooldown");
    Age(session, window, 100_000);
    Usage(path, 6, 119_000, 119_999);
    await Silent(request, "19,999 tokens since the last report");
    Usage(path, 7, 129_000, 130_000);
    VerifyUsage(await Invoke(request), "130,000", "32.5", "270,000");

    // The same session and window IDs must still have separate per-thread baselines.
    string child = Guid.NewGuid().ToString();
    string childPath = Rollout(child, window);
    string childRequest = Request(childPath, child);
    Usage(childPath, 3, 180_000, 200_000);
    await Silent(childRequest, "the child's first observation despite 20,000 tokens of growth");
    Age(child, window, 180_000);
    VerifyUsage(await Invoke(childRequest, registeredCommand), "200,000", "50.0", "200,000");
    Age(session, window, 130_000);

    string next = Guid.NewGuid().ToString();
    File.AppendAllText(path, Record(8, "compacted", new
    {
        window_number = 1, previous_window_id = window, window_id = next, replacement_history = Array.Empty<object>(),
    }), utf8);
    await Silent(request, "an empty window after compaction");
    Usage(path, 9, 220_000, 240_000);
    await Silent(request, "a new window in the same turn");
    Age(session, next, 220_000);
    VerifyUsage(await Invoke(request), "240,000", "60.0", "160,000");

    // A late background completion must respect the panel's cleared-thread marker.
    using (var db = OpenUsage())
    using (var cleanup = db.CreateCommand())
    {
        cleanup.CommandText = """
            DELETE FROM usage_snapshots WHERE thread_id=$child;
            INSERT INTO cleared_threads(thread_id) VALUES ($child);
            """;
        cleanup.Parameters.AddWithValue("$child", child);
        cleanup.ExecuteNonQuery();
        await Silent(childRequest, "a thread cleared by the panel");
        cleanup.CommandText = "SELECT COUNT(*) FROM usage_snapshots WHERE thread_id=$child";
        Require((long)cleanup.ExecuteScalar()! == 0, "A delayed hook recreated a cleared baseline.");
    }
    Console.WriteLine("Thread Memory PostToolUse checks passed.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"Hook verification failed. {error.Message}");
    return 1;
}
finally
{
    Directory.Delete(home, recursive: true);
}

string VerifyRegistration()
{
    var config = JsonElement.Parse(File.ReadAllText(Path.Combine(plugin, "hooks", "hooks.json")));
    var group = config.GetProperty("hooks").GetProperty("PostToolUse").EnumerateArray().Single();
    var hook = group.GetProperty("hooks").EnumerateArray().Single();
    Require(group.GetProperty("matcher").GetString() == ".*" && hook.GetProperty("type").GetString() == "command"
        && hook.GetProperty("async").GetBoolean(), "Expected an asynchronous command for every PostToolUse event.");
    string command = hook.GetProperty("command").GetString()!;
    Require(command == "& \"$env:PLUGIN_ROOT/bin/Thread-Memory.exe\" hook post-tool-use",
        "The registered hook must run the packaged CLI's post-tool-use command.");
    return command;
}

async Task VerifyInvalidInputs(string path)
{
    // Run with an eligible snapshot so a fallback to the ambient thread cannot pass as silence.
    await Silent("{", "malformed JSON");
    await Silent("{}", "missing fields");
    await Silent(Request(null), "no transcript");
    await Silent(Request(Path.Combine(home, "absent.jsonl")), "a missing transcript");
    await Silent(Request(path, name: "PreToolUse"), "the wrong event");
    await Silent(Request(path, Guid.NewGuid().ToString()), "an unrelated agent");
    await Silent(Request(path, sessionId: Guid.NewGuid().ToString()), "a different session");
    await Silent(Request(path, turnId: Guid.NewGuid().ToString()), "a different turn");
    foreach (bool missingWindow in new[] { true, false })
    {
        string id = Guid.NewGuid().ToString();
        string partial = Rollout(id, missingWindow ? null : window, capacity: missingWindow ? 400_000 : null);
        Usage(partial, 3, 30_000, 50_000);
        await Silent(Request(partial, id), missingWindow ? "no window UUID" : "no turn capacity");
    }
    using var database = OpenUsage();
    using var command = database.CreateCommand();
    command.CommandText = "SELECT count(*) FROM usage_snapshots";
    Require((long)command.ExecuteScalar()! == 1, "Invalid observations created extra usage baselines.");
}

static void VerifyUsage(string response, string used, string percent, string remaining)
{
    string text = $"<context_window_usage>Estimated usage: {used} / 400,000 tokens ({percent}% used). " +
        $"{remaining} tokens remaining.</context_window_usage>";
    var expected = JsonSerializer.SerializeToElement(new
    {
        hookSpecificOutput = new { hookEventName = "PostToolUse", additionalContext = text },
    });
    Require(response.Length > 0 && JsonElement.DeepEquals(JsonElement.Parse(response), expected),
        $"Expected only the usage snapshot {text}. Got '{response}'.");
}

SqliteConnection OpenUsage()
{
    var database = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(home, "state", "plugins", "thread-memory", "handoff.sqlite3"),
        Mode = SqliteOpenMode.ReadWrite, Pooling = false,
    }.ToString());
    database.Open();
    return database;
}

// Move the stored clock back without changing the token baseline or sleeping.
void Age(string thread, string windowId, int expectedTokens, int seconds = 180)
{
    using var database = OpenUsage();
    using var command = database.CreateCommand();
    command.CommandText = """
        UPDATE usage_snapshots SET reported_at = $time
        WHERE thread_id = $thread AND window_id = $window AND used_tokens = $tokens
        """;
    command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds);
    command.Parameters.AddWithValue("$thread", thread);
    command.Parameters.AddWithValue("$window", windowId);
    command.Parameters.AddWithValue("$tokens", expectedTokens);
    Require(command.ExecuteNonQuery() == 1, $"Missing {expectedTokens}-token baseline for {thread} in {windowId}.");
}

string Rollout(string thread, string? windowId, int? capacity = 400_000)
{
    string path = Path.Combine(home, "sessions", $"rollout-2026-01-01T00-00-00-{thread}.jsonl");
    File.WriteAllText(path, Record(1, "session_meta", new
    {
        id = thread, session_id = session, parent_thread_id = thread == session ? null : session,
        context_window = new { window_id = windowId },
    }) + Record(2, "event_msg", new { type = "task_started", turn_id = turn, model_context_window = capacity }), utf8);
    return path;
}

string Record(int ordinal, string type, object payload) =>
    JsonSerializer.Serialize(new { timestamp = $"2026-01-01T00:00:{ordinal:00}Z", ordinal, type, payload }, json) + "\n";

void Usage(string path, int ordinal, int input, int total) =>
    File.AppendAllText(path, Record(ordinal, "token_usage_record", new
    {
        turn_id = turn, response_id = $"response-{ordinal}", usage = new { input_tokens = input, total_tokens = total },
    }), utf8);

string Request(string? path, string? agent = null, string name = "PostToolUse", string? sessionId = null, string? turnId = null) =>
    JsonSerializer.Serialize(new
    {
        session_id = sessionId ?? session, turn_id = turnId ?? turn, agent_id = agent, transcript_path = path, cwd = home,
        hook_event_name = name, tool_name = "Bash", tool_input = new { command = "example" },
        tool_response = "private tool output", tool_use_id = "call-1",
    }, json);

async Task Silent(string request, string reason)
{
    string output = await Invoke(request);
    Require(output.Length == 0, $"Expected silence for {reason}. Got {output}");
}

async Task<string> Invoke(string request, string? command = null)
{
    var start = new ProcessStartInfo(command is null ? cli : "pwsh")
    {
        WorkingDirectory = home, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
    };
    start.Environment["CODEX_HOME"] = home;
    start.Environment["CODEX_SQLITE_HOME"] = home;
    start.Environment["CODEX_THREAD_ID"] = session;
    if (command is null)
    {
        start.ArgumentList.Add("hook");
        start.ArgumentList.Add("post-tool-use");
    }
    else
    {
        string root = Path.Combine(home, "plugin with spaces");
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        File.Copy(cli, Path.Combine(root, "bin", "Thread-Memory.exe"));
        start.Environment["PLUGIN_ROOT"] = root;
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command", command })
            start.ArgumentList.Add(argument);
    }
    using var process = Process.Start(start) ?? throw new InvalidOperationException("The hook did not start.");
    Task<string> output = process.StandardOutput.ReadToEndAsync();
    Task<string> error = process.StandardError.ReadToEndAsync();
    await process.StandardInput.WriteAsync(request);
    process.StandardInput.Close();
    try
    {
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }
    catch (TimeoutException)
    {
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
        throw new TimeoutException("PostToolUse timed out.");
    }
    string stderr = await error;
    Require(process.ExitCode == 0 && stderr.Length == 0, $"PostToolUse exited {process.ExitCode}. {stderr}");
    return await output;
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static string PluginDirectory([CallerFilePath] string source = "") =>
    Path.GetDirectoryName(Path.GetDirectoryName(source))!;
