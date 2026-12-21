using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ThreadMemoryHook;
using Tomlyn;

namespace ThreadMemoryPanel;

internal static class PanelCleanup
{
    private static readonly string[] NoteTables =
    [
        "handoffs", "handoff_history", "memory_revisions", "topic_revisions", "topic_fork_initializations",
    ];
    private static readonly string[] AuxiliaryTables =
    [
        "memory_reads", "topic_reads", "usage_snapshots", "child_compactions", "reminder_claims", "rollout_scan_checkpoints", "hook_diagnostics",
        "reminder_delivery_policies", "reminder_deliveries", "reminder_compactions",
    ];

    internal static JsonObject Run(string home, JsonElement args)
    {
        var store = new HookStore(home);
        bool confirm = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("thread_ids", out _);
        string? warning = null;
        try
        {
            HashSet<string> candidates;
            if (confirm)
            {
                var requested = args.GetProperty("thread_ids");
                if (requested.ValueKind != JsonValueKind.Array)
                    return Unavailable("Expected a list of confirmed thread UUIDs.");
                candidates = requested.EnumerateArray().Select(PanelFiles.ThreadId).ToHashSet(StringComparer.Ordinal);
            }
            else
            {
                candidates = StoredThreads(store);
                try
                {
                    using var index = OpenSearchIndex(home, SqliteOpenMode.ReadOnly);
                    if (index is not null)
                    {
                        using var command = index.CreateCommand();
                        command.CommandText = "SELECT DISTINCT owner_thread_id FROM rollout_files";
                        candidates.UnionWith(ThreadIds(command));
                    }
                }
                catch (Exception error) when (IsReadFailure(error))
                {
                    warning = "Could not read the rollout search index. Retry cleanup later.";
                }
            }

            int requestedCount = candidates.Count;
            RemoveIndexedThreads(home, candidates);
            LocalRollout[] rollouts = [];
            if (candidates.Count > 0)
            {
                candidates.ExceptWith(PanelFiles.SessionIndexThreads(home));
                if (candidates.Count > 0)
                {
                    rollouts = LocalRollout.Discover(home).ToArray();
                    foreach (var rollout in rollouts)
                    {
                        candidates.Remove(rollout.Owner);
                        candidates.Remove(rollout.Segment);
                    }
                }
            }

            var result = new JsonObject { ["status"] = "ok" };
            if (confirm)
            {
                int keptCount = 0;
                if (candidates.Count > 0)
                {
                    var kept = ReferencedSources(candidates, rollouts);
                    keptCount = kept.Count;
                    if (keptCount > 0)
                    {
                        candidates.ExceptWith(kept);
                        result["kept_thread_ids"] = IdArray(kept);
                        result["reason"] = "Surviving attached threads or rollout history still reference these threads.";
                    }
                    // Unarchive can insert the index row and move the rollout behind the directory scan.
                    RemoveIndexedThreads(home, candidates);
                }

                int skippedCount = requestedCount - keptCount - candidates.Count;
                if (skippedCount > 0)
                    result["skipped_thread_count"] = skippedCount;

                int deleted = ClearStoredThreads(store, candidates);
                try
                {
                    if (candidates.Count > 0)
                    {
                        using var index = OpenSearchIndex(home, SqliteOpenMode.ReadWrite);
                        if (index is not null)
                            deleted += DeleteSearchRows(index, candidates);
                    }
                }
                catch (Exception error) when (IsReadFailure(error))
                {
                    warning = "Could not clear the rollout search index. Retry cleanup later.";
                }
                result["deleted"] = deleted;
            }
            result["thread_ids"] = IdArray(candidates);
            if (warning is not null)
                result["index_warning"] = warning;
            return result;
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            return Unavailable("Could not verify the local thread index or stored thread data.");
        }
    }

    private static void RemoveIndexedThreads(string home, HashSet<string> candidates)
    {
        if (candidates.Count == 0)
            return;
        string path = SessionFiles.ActiveStateDatabase(home, out _)
            ?? throw new InvalidDataException("The Codex thread store is not local.");
        using var database = PanelFiles.OpenDatabase(path, SqliteOpenMode.ReadOnly);
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT status FROM backfill_state WHERE id = 1";
        if (!Equals(command.ExecuteScalar(), "complete"))
            throw new InvalidDataException("The local Codex thread index has not finished backfilling.");

        var fields = new List<(string Table, string Column)>
        {
            ("threads", "id"), ("thread_spawn_edges", "child_thread_id"), ("thread_spawn_edges", "parent_thread_id"),
        };
        command.CommandText = "SELECT 1 FROM pragma_table_info('threads') WHERE name = 'attached_thread_parent_id'";
        if (command.ExecuteScalar() is not null)
            fields.Add(("threads", "attached_thread_parent_id"));
        foreach (string[] batch in candidates.ToArray().Chunk(200))
        {
            command.Parameters.Clear();
            var parameters = new string[batch.Length];
            for (int i = 0; i < batch.Length; i++)
            {
                parameters[i] = $"$id{i}";
                command.Parameters.AddWithValue(parameters[i], batch[i]);
            }
            string list = string.Join(", ", parameters);
            command.CommandText = string.Join(" UNION ALL ", fields.Select(field =>
                $"SELECT {field.Column} FROM {field.Table} WHERE {field.Column} IN ({list})"));
            using var rows = command.ExecuteReader();
            while (rows.Read())
                candidates.Remove(rows.GetString(0));
        }
    }

    private static HashSet<string> ReferencedSources(HashSet<string> sources, IEnumerable<LocalRollout> rollouts)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rollout in rollouts)
        {
            JsonElement header;
            try
            {
                header = rollout.ReadHeader();
            }
            catch (Exception error) when (IsReadFailure(error))
            {
                // Only a verified header can establish an attachment or external history dependency.
                continue;
            }

            if (SessionFiles.Property(header, "attached_thread").ValueKind == JsonValueKind.True)
                Protect(SessionFiles.String(header, "forked_from_id"));
            var historyBase = SessionFiles.Property(header, "history_base");
            Protect(SessionFiles.String(historyBase, "thread_id"));
            if (referenced.Count == sources.Count)
                break;
        }
        return referenced;

        void Protect(string? id)
        {
            if (!Guid.TryParseExact(id, "D", out var uuid))
                return;
            string target = uuid.ToString("D");
            if (sources.Contains(target))
                referenced.Add(target);
        }
    }

    private static HashSet<string> StoredThreads(HookStore store)
    {
        using var database = store.OpenRead();
        if (database is null)
            return new(StringComparer.Ordinal);
        using var command = database.CreateCommand();
        command.CommandText = string.Join(" UNION ", NoteTables.Concat(ExistingAuxiliaryTables(database))
            .Select(table => $"SELECT thread_id FROM {table}"));
        return ThreadIds(command);
    }

    private static HashSet<string> ThreadIds(SqliteCommand command)
    {
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (rows.GetString(0) is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var id))
                throw new InvalidDataException("Saved thread data contains an invalid thread UUID.");
            identifiers.Add(id.ToString("D"));
        }
        return identifiers;
    }

    private static string[] ExistingAuxiliaryTables(SqliteConnection database, SqliteTransaction? transaction = null)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        using var rows = command.ExecuteReader();
        var tables = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read())
            tables.Add(rows.GetString(0));
        return AuxiliaryTables.Where(tables.Contains).ToArray();
    }

    private static int ClearStoredThreads(HookStore store, HashSet<string> candidates)
    {
        if (candidates.Count == 0)
            return 0;
        using var database = store.OpenWrite();
        using var transaction = database.BeginTransaction(deferred: false);
        string[] auxiliary = ExistingAuxiliaryTables(database, transaction);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO cleared_threads (thread_id) VALUES ($thread)
            ON CONFLICT(thread_id) DO NOTHING;
            """;
        foreach (string table in NoteTables.Concat(auxiliary))
            command.CommandText += $"\nDELETE FROM {table} WHERE thread_id = $thread;";

        int removed = ExecuteForThreads(command, candidates);
        transaction.Commit();
        return removed;
    }

    private static int DeleteSearchRows(SqliteConnection database, HashSet<string> candidates)
    {
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM rollout_files WHERE owner_thread_id = $thread";
        int removed = ExecuteForThreads(command, candidates);
        transaction.Commit();
        return removed;
    }

    private static int ExecuteForThreads(SqliteCommand command, HashSet<string> candidates)
    {
        var identifier = command.Parameters.Add("$thread", SqliteType.Text);
        int removed = 0;
        foreach (string thread in candidates)
        {
            identifier.Value = thread;
            removed += command.ExecuteNonQuery();
        }
        return removed;
    }

    private static SqliteConnection? OpenSearchIndex(string home, SqliteOpenMode mode)
    {
        string path = Path.Combine(home, "state", "plugins", "thread-memory", "rollout-index.sqlite3");
        try
        {
            File.GetAttributes(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        var database = PanelFiles.OpenDatabase(path, mode, foreignKeys: true);
        try
        {
            using var command = database.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            if (command.ExecuteScalar() is not (1L or 2L))
                throw new InvalidDataException("Unsupported rollout index schema.");
            if (mode == SqliteOpenMode.ReadWrite)
            {
                command.CommandText = "PRAGMA secure_delete = ON";
                command.ExecuteNonQuery();
            }
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    private static bool IsReadFailure(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or ArgumentException or SqliteException or InvalidOperationException or JsonException or TomlException
        or NotSupportedException or FormatException;

    private static JsonArray IdArray(IEnumerable<string> ids) =>
        new(ids.Order(StringComparer.Ordinal).Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());

    private static JsonObject Unavailable(string reason) => new()
        { ["status"] = "unavailable", ["thread_ids"] = new JsonArray(), ["reason"] = reason };
}
