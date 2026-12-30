using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Tomlyn;

namespace ThreadErrorRecovery;

internal sealed record HistoricalTurn(string Thread, string Turn, long At, JsonObject Identity, string? Alias = null);

internal static class History
{
    private sealed class ThreadInfo
    {
        internal string? Parent, Name, Nickname, Path, Role;
        internal bool Agent;

        internal void Source(JsonElement source)
        {
            var agent = Field(source, "subagent");
            if (agent.ValueKind == JsonValueKind.Undefined) agent = Field(source, "subAgent");
            Agent |= agent.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
                source.ValueKind == JsonValueKind.String && source.GetString() == "subagent";
            var spawn = Field(agent, "thread_spawn");
            Parent ??= Text(spawn, "parent_thread_id");
            Path ??= Text(spawn, "agent_path");
            Nickname ??= Text(spawn, "agent_nickname");
            Role ??= Text(spawn, "agent_role");
        }
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var field) ? field : default;

    private static string? Text(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.String } field && field.GetString()?.Trim() is { Length: > 0 } s ? s : null;

    private static JsonObject Identity(Dictionary<string, ThreadInfo> threads, string id)
    {
        var info = threads.GetValueOrDefault(id);
        string root = id;
        var seen = new HashSet<string> { id };
        while (threads.GetValueOrDefault(root)?.Parent is string parent && seen.Add(parent)) root = parent;
        bool agent = info != null && (info.Agent || info.Parent != null || info.Path is not (null or "/root") ||
            info.Role != null || info.Nickname != null);
        return new JsonObject
        {
            ["kind"] = info == null ? "unknown" : agent ? "subagent" : "main",
            ["rootId"] = root, ["chatName"] = threads.GetValueOrDefault(root)?.Name,
            ["name"] = info?.Nickname ?? info?.Name ?? info?.Role, ["agentPath"] = info?.Path,
        };
    }

    internal static List<HistoricalTurn> Read(string home, out int skipped)
    {
        var threads = new Dictionary<string, ThreadInfo>();
        var raw = new Dictionary<(string Thread, string Turn), long>();
        var inherited = new HashSet<(string Thread, string Turn)>();
        skipped = HistoryRollouts.Read(home, (id, turn, at, copied) =>
        {
            if (copied) inherited.Add((id, turn));
            else raw.TryAdd((id, turn), at);
        }, (id, meta) =>
        {
            var info = new ThreadInfo
            {
                Parent = Text(meta, "parent_thread_id"),
                Name = Text(meta, "name"), Nickname = Text(meta, "agent_nickname"), Path = Text(meta, "agent_path"),
                Role = Text(meta, "agent_role"), Agent = Text(meta, "thread_source") == "subagent",
            };
            info.Source(Field(meta, "source"));
            threads[id] = info;
        });

        string? state = null;
        try { state = ThreadLabels.Database(home); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or TomlException) { skipped++; }
        if (state != null) skipped += ReadDatabase(state, db => ReadThreads(db, threads));

        var turns = raw.ToDictionary(pair => pair.Key, pair => new HistoricalTurn(pair.Key.Thread,
            pair.Key.Turn, pair.Value, Identity(threads, pair.Key.Thread)));
        // Archived rollouts can have a new session_meta.id while the history index retains the
        // old one. Only reconcile a missing thread with a single matching rollout completion.
        var matches = raw.ToLookup(pair => (pair.Key.Turn, pair.Value / 1000), pair => pair.Key.Thread);
        if (state != null)
        {
            string path = Path.Combine(Path.GetDirectoryName(state)!, "thread_history_1.sqlite");
            skipped += ReadDatabase(path, db => ReadIndex(db, (thread, turn, at) =>
            {
                if (turns.ContainsKey((thread, turn)) || inherited.Contains((thread, turn))) return;
                var candidates = matches[(turn, at / 1000)];
                if (!threads.ContainsKey(thread) && candidates.Count() == 1)
                {
                    var key = (candidates.First(), turn);
                    turns[key] = turns[key] with { Alias = thread };
                    return;
                }
                turns.Add((thread, turn), new(thread, turn, at, Identity(threads, thread)));
            }));
        }
        return turns.Values.ToList();
    }

    private static int ReadDatabase(string path, Action<SqliteConnection> read)
    {
        if (!File.Exists(path)) return 0;
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1,
            }.ToString());
            db.Open();
            read(db);
            return 0;
        }
        catch (Exception error) when (error is SqliteException or InvalidCastException or IOException
            or UnauthorizedAccessException or InvalidOperationException) { return 1; }
    }

    private static void ReadIndex(SqliteConnection db, Action<string, string, long> add)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT thread_id,turn_id,completed_at,error_json FROM thread_turns
            WHERE status='failed' AND error_json IS NOT NULL AND completed_at > 0
            """;
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            if (rows.GetValue(0) is not string thread || !Guid.TryParseExact(thread, "D", out _) ||
                rows.GetValue(1) is not string turn || string.IsNullOrWhiteSpace(turn) ||
                rows.GetValue(2) is not long at || at is <= 0 or > 253402300799 ||
                rows.GetValue(3) is not string error) continue;
            try
            {
                using var json = JsonDocument.Parse(error);
                if (Text(json.RootElement, "codexErrorInfo") == "cyberPolicy") add(thread, turn, at * 1000);
            }
            catch (JsonException) { }
        }
    }

    private static void ReadThreads(SqliteConnection db, Dictionary<string, ThreadInfo> threads)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT name FROM pragma_table_info('threads')";
        var columns = new HashSet<string>();
        using (var schema = cmd.ExecuteReader())
            while (schema.Read()) columns.Add(schema.GetString(0));
        string Column(string name) => columns.Contains(name) ? name : "NULL";
        if (columns.Contains("id"))
        {
            cmd.CommandText = $"""
                SELECT id,{Column("name")},{Column("title")},{Column("agent_nickname")},{Column("agent_path")},
                    {Column("agent_role")},{Column("thread_source")},{Column("source")} FROM threads
                """;
            using var rows = cmd.ExecuteReader();
            string? Value(int i) => (rows.GetValue(i) as string)?.Trim() is { Length: > 0 } s ? s : null;
            while (rows.Read())
            {
                if (Value(0) is not string id) continue;
                if (!threads.TryGetValue(id, out var info)) threads[id] = info = new();
                info.Name = Value(1) ?? info.Name ?? Value(2);
                info.Nickname = Value(3) ?? info.Nickname;
                info.Path = Value(4) ?? info.Path;
                info.Role = Value(5) ?? info.Role;
                var source = Value(7);
                info.Agent |= Value(6) == "subagent" || source == "subagent";
                if (source?.StartsWith('{') != true) continue;
                try
                {
                    using var json = JsonDocument.Parse(source);
                    info.Source(json.RootElement);
                }
                catch (JsonException) { }
            }
        }
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE name='thread_spawn_edges'";
        if (cmd.ExecuteScalar() == null) return;
        cmd.CommandText = "SELECT child_thread_id,parent_thread_id FROM thread_spawn_edges";
        using var edges = cmd.ExecuteReader();
        while (edges.Read())
        {
            if (edges.GetValue(0) is not string child || edges.GetValue(1) is not string parent) continue;
            if (!threads.TryGetValue(child, out var info)) threads[child] = info = new();
            info.Parent = parent;
        }
    }
}
