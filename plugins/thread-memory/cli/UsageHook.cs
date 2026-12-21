using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ThreadMemoryHook;

namespace ThreadMemoryCli;

internal static class UsageHook
{
    private const int IntervalSeconds = 180;
    private const int GrowthTokens = 20_000;

    internal static int Run()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            using var request = JsonDocument.Parse(input);
            if (Report(request.RootElement) is string message)
            {
                var response = new JsonObject
                {
                    ["hookSpecificOutput"] = new JsonObject
                    {
                        ["hookEventName"] = "PostToolUse",
                        ["additionalContext"] = message,
                    },
                };
                using var output = new Utf8JsonWriter(Console.OpenStandardOutput());
                response.WriteTo(output);
            }
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidDataException or CliInputException or RolloutReadException
            or HistoryIndexUnavailable or SqliteException)
        {
            // A missing, incomplete or busy rollout is normal during asynchronous delivery.
            // Never turn it into a warning or pass request contents back to the model.
        }
        return 0;
    }

    private static string? Report(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object || request.Text("hook_event_name") != "PostToolUse"
            || request.Text("transcript_path") is not { Length: > 0 } path
            || request.Text("turn_id") is not { Length: > 0 } turn
            || !Guid.TryParse(request.Text("session_id"), out var session))
            return null;

        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        var options = CliOptions.Parse(["context", "--rollout", path]);
        var source = HistorySource.Open(options);
        var header = source.Segments[^1].Header;
        if (!Guid.TryParse(source.ThreadId, out var thread)
            || !Guid.TryParse(header.Text("session_id"), out var owner) || session != owner
            || !HistoryWire.Null(request.Get("agent_id")) &&
                (!Guid.TryParse(request.Text("agent_id"), out var agent) || agent != thread))
            return null;

        var usage = HistoryTokens.ReadContext(source);
        if (usage.Turn != turn || usage.WindowId is not Guid window || usage.Initial is not long initial
            || usage.Used is not long used || usage.Capacity is not long capacity
            || !ClaimReport(options.Home, thread, window, initial, used))
            return null;

        long remaining = Math.Max(0, capacity - used);
        return FormattableString.Invariant(
            $"<context_window_usage>Estimated usage: {used:N0} / {capacity:N0} tokens ({100m * used / capacity:F1}% used). {remaining:N0} tokens remaining.</context_window_usage>");
    }

    private static bool ClaimReport(string home, Guid thread, Guid window, long initial, long used)
    {
        using var db = new HookStore(home).OpenWrite();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS usage_snapshots (
                thread_id TEXT NOT NULL, window_id TEXT NOT NULL,
                reported_at INTEGER NOT NULL, used_tokens INTEGER NOT NULL,
                PRIMARY KEY (thread_id, window_id)
            ) WITHOUT ROWID;
            SELECT reported_at <= $cutoff AND used_tokens <= $baseline FROM usage_snapshots
            WHERE thread_id = $thread AND window_id = $window;
            """;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        command.Parameters.AddWithValue("$thread", thread.ToString("D"));
        command.Parameters.AddWithValue("$window", window.ToString("D"));
        command.Parameters.AddWithValue("$cutoff", now - IntervalSeconds);
        command.Parameters.AddWithValue("$baseline", used - GrowthTokens);
        object? eligible = command.ExecuteScalar();
        if (eligible is 0L)
            return false;

        command.Parameters.AddWithValue("$now", now);
        if (eligible is null)
        {
            command.CommandText = """
                INSERT OR IGNORE INTO usage_snapshots (thread_id, window_id, reported_at, used_tokens)
                SELECT $thread, $window, $now, $initial
                WHERE NOT EXISTS (SELECT 1 FROM cleared_threads WHERE thread_id = $thread)
                """;
            command.Parameters.AddWithValue("$initial", initial);
            command.ExecuteNonQuery();
            return false;
        }

        // Concurrent completions must check both gates and advance the baseline in one write.
        command.CommandText = """
            UPDATE usage_snapshots SET reported_at = $now, used_tokens = $used
            WHERE thread_id = $thread AND window_id = $window
              AND reported_at <= $cutoff AND used_tokens <= $baseline
            """;
        command.Parameters.AddWithValue("$used", used);
        return command.ExecuteNonQuery() == 1;
    }
}
