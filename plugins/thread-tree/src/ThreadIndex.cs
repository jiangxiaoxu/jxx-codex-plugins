using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Serialization;

namespace ThreadTree;

internal static class ThreadIndex
{
    private sealed record Root(string Id, string Title, string Cwd, long CreatedAt, long UpdatedAt);
    private sealed record Agent(string Id, string ParentId, string Path, string Role, string Nickname,
        string Model, long CreatedAt, long UpdatedAt, string Status);

    internal static JsonObject Read(string home)
    {
        string database = DatabasePath(home);
        long capturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        List<Root> threads = [];
        List<Agent> children = [];
        ReadRows(database, threads, children);

        JsonArray roots = [], agents = [];
        var byParent = children.OrderBy(child => child.CreatedAt).ThenBy(child => child.Id, StringComparer.Ordinal)
            .ToLookup(child => child.ParentId);
        Queue<string> pending = new();
        foreach (var root in threads.OrderByDescending(row => row.UpdatedAt).ThenByDescending(row => row.Id, StringComparer.Ordinal))
        {
            if (root.Title.Length == 0 && !byParent.Contains(root.Id))
                continue;

            // Each child has exactly one incoming edge. Starting only at roots excludes orphans,
            // disconnected cycles and descendants hidden behind archived or attached threads.
            int start = agents.Count;
            pending.Enqueue(root.Id);
            while (pending.TryDequeue(out var parent))
                foreach (var child in byParent[parent])
                {
                    agents.Add((JsonNode)new JsonObject
                    {
                        ["id"] = child.Id, ["parentId"] = parent, ["path"] = child.Path, ["role"] = child.Role,
                        ["nickname"] = child.Nickname, ["model"] = child.Model, ["createdAt"] = child.CreatedAt,
                        ["updatedAt"] = child.UpdatedAt, ["status"] = child.Status,
                    });
                    pending.Enqueue(child.Id);
                }
            roots.Add((JsonNode)new JsonObject
            {
                ["id"] = root.Id, ["title"] = root.Title.Length == 0 ? root.Id : root.Title,
                ["cwd"] = root.Cwd, ["createdAt"] = root.CreatedAt, ["updatedAt"] = root.UpdatedAt,
                ["agentCount"] = agents.Count - start,
            });
        }

        return new JsonObject
        {
            ["capturedAt"] = capturedAt,
            ["roots"] = roots,
            ["agents"] = agents,
            ["board"] = Board.Read(Path.GetDirectoryName(database)!, roots),
        };
    }

    internal static JsonObject ReadActivity(string home, string rootId, IReadOnlyList<string> ids, long through)
    {
        List<Root> roots = [];
        List<Agent> children = [];
        var paths = ids.ToDictionary(id => id, _ => "");
        ReadRows(DatabasePath(home), roots, children, paths);
        bool visible = roots.Any(root => root.Id == rootId &&
            (root.Title.Length > 0 || children.Any(child => child.ParentId == rootId)));
        var ancestors = children.ToDictionary(child => child.Id);
        JsonArray results = [];
        foreach (string agentId in ids)
        {
            string path = paths[agentId];
            JsonObject? result = null;
            if (visible && Recipient(agentId, rootId, ancestors) is string recipient && Path.IsPathFullyQualified(path))
            {
                // Codex can compress the same indexed page in place.
                if (path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
                if (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        result = Notifications.Read(home, File.Exists(path) ? path : path + ".zst",
                            rootId, agentId, recipient, through);
                    }
                    catch (InvalidOperationException)
                    {
                        // An unavailable history must not hide other agents in the same batch.
                    }
                }
            }
            result ??= new JsonObject
            {
                ["partial"] = true, ["unavailable"] = true, ["items"] = new JsonArray(), ["changes"] = new JsonArray(),
            };
            result["agentId"] = agentId;
            results.Add((JsonNode)result);
        }
        return new JsonObject { ["results"] = results };
    }

    private static string? Recipient(string id, string rootId, Dictionary<string, Agent> agents)
    {
        if (id == rootId) return "/root";
        if (!agents.TryGetValue(id, out var selected) || !selected.Path.StartsWith('/') || selected.Path == "/root")
            return null;
        string parent = selected.ParentId;
        for (int depth = 0; depth < agents.Count; depth++)
        {
            if (parent == rootId) return selected.Path;
            if (!agents.TryGetValue(parent, out var next)) return null;
            parent = next.ParentId;
        }
        return null;
    }

    internal static SqliteConnection ReadOnlyConnection(string database) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1,
        }.ToString());

    private static void ReadRows(string database, List<Root> threads, List<Agent> children,
        Dictionary<string, string>? targets = null)
    {
        try
        {
            Query(database, threads, children, targets);
        }
        catch (SqliteException error)
        {
            string message = error.SqliteErrorCode switch
            {
                5 or 6 => "The Codex thread index is busy. Refresh to try again.",
                14 => "Cannot open state_5.sqlite. Check the Codex SQLite directory and refresh.",
                _ => "Cannot read the local Codex thread index. Check state_5.sqlite and refresh.",
            };
            throw new InvalidOperationException(message, error);
        }
    }

    private static void Query(string database, List<Root> threads, List<Agent> children, Dictionary<string, string>? targets)
    {
        using var connection = ReadOnlyConnection(database);
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='backfill_state'";
        if (command.ExecuteScalar() is 1L)
        {
            command.CommandText = "SELECT status FROM backfill_state WHERE id = 1";
            if (!Equals(command.ExecuteScalar(), "complete"))
                throw new InvalidOperationException("Codex is still indexing threads. Refresh when indexing is complete.");
        }

        var columns = Columns(command, "threads");
        var edges = Columns(command, "thread_spawn_edges");
        if (!columns.Contains("id") || !columns.Contains("archived")
            || !(columns.Contains("source") || columns.Contains("thread_source"))
            || !edges.Contains("parent_thread_id") || !edges.Contains("child_thread_id"))
            throw new InvalidOperationException("The local Codex index is missing thread or spawn data. Check state_5.sqlite.");

        // state_5.sqlite gains columns as Codex updates. Only project known metadata columns.
        string Field(string name) => columns.Contains(name) ? $"t.{name}" : "NULL";
        string Label(string name) => $"CASE WHEN e.child_thread_id IS NULL THEN substr({Field(name)}, 1, 256) END";
        string scope = "", rollout = "NULL";
        if (targets is not null)
        {
            // Reuse the snapshot filters for every ancestor. An untitled root is only visible with a child.
            var parameters = targets.Keys.Select((id, i) => command.Parameters.AddWithValue($"$id{i}", id).ParameterName);
            string ids = string.Join(", ", parameters);
            scope = $"""
                AND t.id IN (
                    WITH RECURSIVE chain(id) AS (
                        SELECT id FROM threads WHERE id IN ({ids}) UNION
                        SELECT e.parent_thread_id FROM thread_spawn_edges e JOIN chain ON e.child_thread_id = chain.id
                    )
                    SELECT id FROM chain UNION SELECT child_thread_id FROM thread_spawn_edges WHERE parent_thread_id IN ({ids})
                )
                """;
            rollout = $"CASE WHEN t.id IN ({ids}) THEN {Field("rollout_path")} END";
        }
        command.CommandText = $"""
            SELECT t.id, e.parent_thread_id, {Field("source")}, {Field("thread_source")},
                   {Field("agent_path")}, {Field("agent_role")}, {Field("agent_nickname")},
                   {Field("created_at_ms")}, {Field("created_at")}, {Field("updated_at_ms")}, {Field("updated_at")},
                   {Field("model")}, {(edges.Contains("status") ? "e.status" : "NULL")},
                   {Label("name")}, {Label("title")}, {Label("preview")}, {Field("cwd")}, {rollout}
            FROM threads AS t LEFT JOIN thread_spawn_edges AS e ON e.child_thread_id = t.id
            WHERE t.archived = 0 AND NULLIF({Field("attached_thread_parent_id")}, '') IS NULL
            {scope}
            """;
        using var rows = command.ExecuteReader();
        string Text(int index) => rows.GetValue(index) as string ?? "";
        long Time(int ms, int seconds)
        {
            if (rows.GetValue(ms) is long value and >= -62135596800000L and <= 253402300799999L)
                return value;
            return rows.GetValue(seconds) is long fallback and >= -62135596800L and <= 253402300799L ? fallback * 1000 : 0;
        }
        while (rows.Read())
        {
            string id = Text(0);
            bool spawned = !rows.IsDBNull(1);
            if (!Guid.TryParseExact(id, "D", out _) || !IsVisibleSource(Text(2).Trim(), Text(3), spawned))
                continue;
            if (targets is not null && targets.ContainsKey(id)) targets[id] = Text(17);
            string path = Text(4), role = Text(5), nickname = Text(6);
            long updated = Time(9, 10);
            if (spawned)
                children.Add(new Agent(id, Text(1), path, role, nickname, Text(11), Time(7, 8), updated, Text(12)));
            else if (role.Length == 0 && nickname.Length == 0 && path is "" or "/root")
                threads.Add(new Root(id, Title(Text(13), Text(14), Text(15)), Text(16), Time(7, 8), updated));
        }
    }

    internal static HashSet<string> Columns(SqliteCommand command, string table)
    {
        command.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
        using var rows = command.ExecuteReader();
        HashSet<string> columns = [];
        while (rows.Read())
            columns.Add(rows.GetString(0));
        return columns;
    }

    private static bool IsVisibleSource(string source, string threadSource, bool spawned)
    {
        // Desktop also creates ordinary standalone chats through feature entrypoints.
        // In particular, a chat an agent creates or forks is independent of its creator.
        if (threadSource is not ("" or "user" or "subagent" or "agent_created_thread" or "agent_forked_thread"
            or "page_comment" or "slides_comment" or "sheets_comment" or "ambient_suggestion_task"
            or "avatar_quick_chat" or "chatgpt_handoff" or "code_review" or "codex_replay"
            or "conversation_digest" or "implement_todo" or "local_environment_configuration"
            or "mcp_app_follow_up" or "onboarding_checklist" or "security_remediation" or "security_scan"
            or "voice_chat" or "cloud_threads.create"))
            return false;
        if ((!spawned && threadSource == "subagent") || source == "internal"
            || source.StartsWith("internal_", StringComparison.Ordinal))
            return false;
        if (source.StartsWith('{'))
        {
            try
            {
                using var json = JsonDocument.Parse(source);
                var value = json.RootElement;
                if (value.TryGetProperty("internal", out _))
                    return false;
                if (value.TryGetProperty("subagent", out var agent))
                    return spawned && agent.ValueKind == JsonValueKind.Object && agent.TryGetProperty("thread_spawn", out _);
                return value.TryGetProperty("custom", out var custom) && custom.ValueKind == JsonValueKind.String;
            }
            catch (JsonException) { return false; }
        }
        if (source == "subagent" || source.StartsWith("subagent_", StringComparison.Ordinal))
            return spawned && (source is "subagent" or "subagent_thread_spawn"
                || source.StartsWith("subagent_thread_spawn_", StringComparison.Ordinal));
        return spawned || threadSource.Length != 0 || source is "cli" or "vscode" or "exec" or "mcp";
    }

    private static string Title(params string[] labels)
    {
        foreach (string label in labels)
        {
            if (string.IsNullOrWhiteSpace(label))
                continue;
            var text = string.Join(' ', label.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length <= 200)
                return text;
            return text[..(char.IsHighSurrogate(text[198]) ? 198 : 199)] + "…";
        }
        return "";
    }

    private static string DatabasePath(string home)
    {
        try
        {
            var config = ReadConfig(home);
            if (config.TryGetValue("experimental_thread_store", out var store) &&
                (store is not TomlTable table || !table.TryGetValue("type", out var type) || !Equals(type, "local")))
                throw new InvalidOperationException("Thread Tree requires a local Codex thread store.");
            bool configured = config.TryGetValue("sqlite_home", out var value);
            string? root = configured ? value as string : Environment.GetEnvironmentVariable("CODEX_SQLITE_HOME")?.Trim();
            if (string.IsNullOrWhiteSpace(root))
            {
                if (configured)
                    throw new InvalidOperationException("Set sqlite_home in config.toml to the Codex index directory.");
                root = home;
            }
            if (root == "~" || root.StartsWith("~/", StringComparison.Ordinal) || root.StartsWith(@"~\", StringComparison.Ordinal))
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), root[1..].TrimStart('/', '\\'));
            // Relative environment paths depend on the Codex app server's working directory.
            if (!configured && !Path.IsPathFullyQualified(root))
                throw new InvalidOperationException("Use an absolute CODEX_SQLITE_HOME or set sqlite_home in config.toml.");
            return Path.Combine(Path.GetFullPath(root, home), "state_5.sqlite");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TomlException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException("Cannot resolve the Codex SQLite directory. Check config.toml and CODEX_SQLITE_HOME.", error);
        }
    }

    private static TomlTable ReadConfig(string home)
    {
        string config;
        try
        {
            config = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(Path.Combine(home, "config.toml")));
        }
        catch (FileNotFoundException) { return new TomlTable(); }
        if (config.StartsWith('\uFEFF'))
            throw new TomlException("Unexpected byte order mark.");
        SyntaxParser.ParseStrict(config, validate: true);
        return TomlSerializer.Deserialize(config, ConfigTomlContext.Default.TomlTable)
            ?? throw new TomlException("Missing Codex configuration.");
    }
}

[TomlSerializable(typeof(TomlTable))]
[TomlSourceGenerationOptions(DuplicateKeyHandling = TomlDuplicateKeyHandling.Error)]
internal partial class ConfigTomlContext : TomlSerializerContext;
