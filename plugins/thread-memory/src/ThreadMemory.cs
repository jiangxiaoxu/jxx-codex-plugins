using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ThreadMemoryHook;

internal static class ThreadMemory
{
    internal sealed record Note(string? Summary, long UpdatedUs, long Revision = 0, long EffectiveUs = 0);

    internal sealed class InheritanceUnavailable(Exception inner)
        : Exception($"cannot inherit thread note: {inner.Message}", inner);

    internal sealed class InvalidNoteRollout(string path, string message = "Cannot read a valid session_meta record.")
        : Exception(message)
    {
        internal string Path { get; } = path;
    }

    private const string LegacyRevisions = """
        WITH versions AS (
            SELECT summary, saved_at, window, 1 AS is_current, 0 AS revision FROM handoffs WHERE thread_id = $id
            UNION ALL
            SELECT summary, saved_at, window, 0, revision FROM handoff_history WHERE thread_id = $id
        ), timed AS (
            SELECT *, CASE LENGTH(saved_at)
                WHEN 20 THEN SUBSTR(saved_at, 1, 19) || '.000000Z'
                WHEN 24 THEN SUBSTR(saved_at, 1, 23) || '000Z'
                ELSE saved_at
            END AS at FROM versions WHERE summary <> '' AND saved_at IS NOT NULL
        )
        SELECT summary, saved_at FROM timed
        """;

    internal static Note? ReadForCli(HookStore store, string home, string threadId,
        Func<string, JsonElement> readHeader, bool requireTopics = false, bool prepareForWrite = false)
        => Initialize(store, home, threadId, [], readHeader, requireTopics, prepareForWrite);

    internal static Note? SaveForCli(HookStore store, string threadId, string summary, long expectedRevision)
    {
        using var connection = store.OpenWrite();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureActive(connection, threadId, transaction);
        var current = ReadNote(connection, threadId, transaction: transaction);
        if ((current?.Revision ?? 0) != expectedRevision)
            return null;

        using var insert = CreateRevisionInsert(connection, transaction, threadId);
        if (current is null)
        {
            // A write can start a timeline even when the parent cannot be resolved.
            CopyLegacyRevisions(connection, transaction, insert, threadId);
            current = ReadNote(connection, threadId, transaction: transaction);
        }

        // Sample the time after acquiring the write transaction so a blocked edit
        // cannot appear in an earlier fork's snapshot.
        long updatedUs = HookStore.NowMicroseconds();
        long effectiveUs = Math.Max(updatedUs, current?.EffectiveUs ?? updatedUs);
        AppendRevision(insert, summary, updatedUs, effectiveUs);

        var saved = ReadNote(connection, threadId, transaction: transaction);
        transaction.Commit();
        return saved;
    }

    private static Note? Initialize(HookStore store, string home, string threadId, HashSet<string> visiting,
        Func<string, JsonElement>? readHeader, bool requireTopics, bool prepareForWrite = false, long? snapshotCutoff = null)
    {
        if (visiting.Contains(threadId))
            throw new InvalidDataException($"Cycle in rollout fork ancestry at {threadId}.");
        bool initialized = false;
        using (var connection = store.OpenRead())
        {
            if (connection is not null)
            {
                using var transaction = connection.BeginTransaction(deferred: true);
                if (IsCleared(connection, threadId, transaction))
                    return snapshotCutoff.HasValue ? null : throw ClearedThread(threadId);
                var own = ReadNote(connection, threadId, snapshotCutoff, transaction);
                if (own is not null && !requireTopics)
                    return own;
                initialized = TopicNotes.IsInitialized(connection, threadId, transaction);
                if (initialized && (snapshotCutoff is null || own is not null
                    || ReadNote(connection, threadId, transaction: transaction) is null))
                    return own;
                if (!initialized && snapshotCutoff is long cutoff && ReadLegacy(connection, threadId, cutoff, transaction) is { } legacy)
                    return legacy;
            }
        }

        var header = FindVerifiedHeader(home, threadId, readHeader, out bool original);
        if (header.ValueKind == JsonValueKind.Undefined)
        {
            // A root that first wrote after the cutoff can have this completed timeline.
            // Its stored history remains usable when the original rollout no longer exists.
            return initialized ? null : throw new FileNotFoundException($"No local rollout found for {threadId}.");
        }

        var parent = SessionFiles.Property(header, "forked_from_id");
        var historyBase = SessionFiles.Property(header, "history_base");
        bool attached = SessionFiles.Property(header, "attached_thread").ValueKind == JsonValueKind.True;
        bool ownHistory = historyBase.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            || SessionFiles.String(historyBase, "thread_id") == threadId;
        bool root = (parent.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) && !attached && ownHistory;
        // A spawned agent may share conversation history without sharing notes.
        if (root || IsSubagent(header))
        {
            if (initialized)
                return null;
            if (!prepareForWrite)
            {
                using var connection = store.OpenRead();
                if (connection is null || (ReadNote(connection, threadId) is null && ReadLegacy(connection, threadId) is null))
                    return null;
            }
            return InitializeRevisions(store, threadId, forInheritance: snapshotCutoff.HasValue);
        }

        string parentThreadId;
        long forkUs;
        bool copyTopics = !attached && !initialized;
        try
        {
            if (!original)
                throw new InvalidDataException($"Original rollout required for fork creation time of {threadId}.");
            if (parent.ValueKind != JsonValueKind.String || !Guid.TryParse(parent.GetString(), out Guid parentId))
                throw new InvalidDataException($"Invalid fork parent for {threadId}.");
            forkUs = TimestampUs(SessionFiles.String(header, "timestamp"));
            parentThreadId = parentId.ToString("D");
            visiting.Add(threadId);
            try
            {
                Initialize(store, home, parentThreadId, visiting, readHeader, copyTopics, snapshotCutoff: forkUs);
            }
            finally
            {
                visiting.Remove(threadId);
            }
        }
        catch (Exception error) when (error is IOException or InvalidNoteRollout or InvalidDataException or ArgumentException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new InheritanceUnavailable(error);
        }
        return InitializeRevisions(store, threadId, parentThreadId, forkUs, copyTopics, snapshotCutoff.HasValue);
    }

    internal static JsonElement ReadVerifiedHeader(string home, string threadId, Func<string, JsonElement> readHeader)
    {
        var header = FindVerifiedHeader(home, threadId, readHeader, out _);
        return header.ValueKind == JsonValueKind.Undefined
            ? throw new FileNotFoundException($"No local rollout found for {threadId}.")
            : header;
    }

    private static JsonElement FindVerifiedHeader(string home, string threadId,
        Func<string, JsonElement>? readHeader, out bool original)
    {
        string? path = SessionFiles.FindRollout(home, threadId);
        original = path is not null;
        path ??= SessionFiles.FindRollout(home, threadId, current: true,
            readHeader: readHeader is null ? null : ReadIndexHeader);
        if (path is null)
            return default;
        var header = (readHeader ?? SessionFiles.ReadHeader)(path);
        if (header.ValueKind == JsonValueKind.Undefined)
            throw new InvalidNoteRollout(path);
        if (SessionFiles.String(header, "id") != threadId)
            throw new ArgumentException($"Rollout header does not identify thread {threadId}.");
        return header;

        JsonElement ReadIndexHeader(string filename)
        {
            try
            {
                return readHeader!(filename);
            }
            catch (InvalidNoteRollout)
            {
                return default;
            }
        }
    }

    internal static void EnsureActive(SqliteConnection connection, string threadId, SqliteTransaction transaction)
    {
        if (IsCleared(connection, threadId, transaction))
            throw ClearedThread(threadId);
    }

    private static bool IsCleared(SqliteConnection connection, string threadId, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM cleared_threads WHERE thread_id = $id";
        command.Parameters.AddWithValue("$id", threadId);
        return command.ExecuteScalar() is not null;
    }

    private static FileNotFoundException ClearedThread(string threadId) =>
        new($"The stored notes for {threadId} were cleared.");

    internal static bool IsSubagent(JsonElement header)
    {
        var source = SessionFiles.Property(header, "source");
        if (source.ValueKind == JsonValueKind.Object && source.TryGetProperty("subagent", out _))
            return true;
        if (HasSpawnParent(header)
            || SessionFiles.String(header, "thread_source") == "subagent"
            || SessionFiles.Property(header, "subagent_history_start_ordinal").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            return true;
        string? value = SessionFiles.String(header, "source");
        return value is not null && (value.Equals("subagent", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("subagent_", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasSpawnParent(JsonElement header)
    {
        var parent = SessionFiles.Property(header, "parent_thread_id");
        return parent.ValueKind switch
        {
            JsonValueKind.String => !string.IsNullOrEmpty(parent.GetString()),
            JsonValueKind.True => true,
            JsonValueKind.Number => !parent.TryGetDouble(out double number) || number != 0,
            JsonValueKind.Array => parent.GetArrayLength() > 0,
            JsonValueKind.Object => parent.EnumerateObject().Any(),
            _ => false,
        };
    }

    private static Note? InitializeRevisions(HookStore store, string threadId, string? parent = null, long? forkUs = null,
        bool copyTopics = false, bool forInheritance = false)
    {
        using var connection = store.OpenWrite();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (IsCleared(connection, threadId, transaction))
            return forInheritance ? null : throw ClearedThread(threadId);
        var existing = ReadNote(connection, threadId, transaction: transaction);
        bool initialized = TopicNotes.IsInitialized(connection, threadId, transaction);
        using var insert = CreateRevisionInsert(connection, transaction, threadId);
        // A fallback write may have started the local timeline after the fork was born.
        // Insert its birth revision so earlier descendants can snapshot that interval.
        if (parent is not null && forkUs is long birth
            && (existing is null || ReadNote(connection, threadId, birth, transaction) is null))
        {
            var baseline = ReadNote(connection, parent, birth, transaction)
                ?? ReadLegacy(connection, parent, birth, transaction);
            AppendRevision(insert, baseline?.Summary, baseline is { Summary: not null } ? baseline.UpdatedUs : birth, birth);
        }
        if (!initialized)
        {
            if (existing is null)
                CopyLegacyRevisions(connection, transaction, insert, threadId, forkUs);
            if (copyTopics && parent is not null && forkUs is long cutoff)
                TopicNotes.CopySnapshot(connection, transaction, parent, threadId, cutoff);
            TopicNotes.MarkInitialized(connection, transaction, threadId);
        }

        var current = ReadNote(connection, threadId, transaction: transaction);
        transaction.Commit();
        return current;
    }

    private static SqliteCommand CreateRevisionInsert(SqliteConnection connection, SqliteTransaction transaction, string threadId)
    {
        var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO memory_revisions (thread_id, summary, updated_us, effective_us)
            VALUES ($id, $summary, $updated, $effective)
            """;
        insert.Parameters.AddWithValue("$id", threadId);
        insert.Parameters.Add("$summary", SqliteType.Text);
        insert.Parameters.Add("$updated", SqliteType.Integer);
        insert.Parameters.Add("$effective", SqliteType.Integer);
        return insert;
    }

    private static void AppendRevision(SqliteCommand insert, string? summary, long updatedUs, long effectiveUs)
    {
        insert.Parameters["$summary"].Value = (object?)summary ?? DBNull.Value;
        insert.Parameters["$updated"].Value = updatedUs;
        insert.Parameters["$effective"].Value = effectiveUs;
        insert.ExecuteNonQuery();
    }

    private static void CopyLegacyRevisions(SqliteConnection connection, SqliteTransaction transaction,
        SqliteCommand insert, string threadId, long? forkUs = null)
    {
        using var legacy = connection.CreateCommand();
        legacy.Transaction = transaction;
        legacy.CommandText = LegacyRevisions + "\nORDER BY at, window, is_current, revision";
        legacy.Parameters.AddWithValue("$id", threadId);
        using var versions = legacy.ExecuteReader();
        while (versions.Read())
        {
            long savedUs = TimestampUs(versions.GetString(1));
            AppendRevision(insert, versions.GetString(0), savedUs, Math.Max(savedUs, forkUs ?? savedUs));
        }
    }

    internal static Note? ReadSavedAt(SqliteConnection connection, string threadId, long cutoffUs) =>
        ReadNote(connection, threadId, cutoffUs) ?? ReadLegacy(connection, threadId, cutoffUs);

    private static Note? ReadNote(SqliteConnection connection, string threadId, long? cutoffUs = null, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT summary, updated_us, revision, effective_us FROM memory_revisions WHERE thread_id = $id
            """;
        command.Parameters.AddWithValue("$id", threadId);
        if (cutoffUs is long cutoff)
        {
            command.CommandText += " AND effective_us <= $cutoff";
            command.Parameters.AddWithValue("$cutoff", cutoff);
        }
        command.CommandText += " ORDER BY effective_us DESC, revision DESC LIMIT 1";
        using var row = command.ExecuteReader();
        return row.Read() ? new Note(row.IsDBNull(0) ? null : row.GetString(0), row.GetInt64(1),
            row.GetInt64(2), row.GetInt64(3)) : null;
    }

    private static Note? ReadLegacy(SqliteConnection connection, string threadId, long? cutoffUs = null,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = LegacyRevisions + """

            WHERE NOT EXISTS (SELECT 1 FROM memory_revisions WHERE thread_id = $id)
              AND ($cutoff IS NULL OR at <= $cutoff)
            ORDER BY at DESC, window DESC, is_current DESC, revision DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$id", threadId);
        command.Parameters.AddWithValue("$cutoff", cutoffUs is long cutoff
            ? DateTimeOffset.UnixEpoch.AddTicks(checked(cutoff * 10)).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)
            : DBNull.Value);
        using var row = command.ExecuteReader();
        return row.Read() ? new Note(row.GetString(0), TimestampUs(row.GetString(1))) : null;
    }

    internal static long TimestampUs(string? timestamp)
    {
        int time = timestamp?.IndexOf('T') ?? -1;
        if (timestamp is null || time < 0)
            throw new InvalidDataException("The note or fork timestamp is unavailable.");
        int zone = timestamp.AsSpan(time + 1).IndexOfAny('+', '-', 'Z');
        if (zone < 0)
            throw new InvalidDataException("The note or fork timestamp has no UTC offset.");
        zone += time + 1;
        int fraction = timestamp.AsSpan(time + 1, zone - time - 1).IndexOfAny('.', ',');
        if (fraction >= 0)
        {
            fraction += time + 1;
            int precision = Math.Min(6, zone - fraction - 1);
            // Python fromisoformat truncates the fractional seconds to microseconds.
            timestamp = timestamp[..fraction] + "." + timestamp.Substring(fraction + 1, precision) + timestamp[zone..];
        }
        if (!DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            throw new InvalidDataException("Invalid note or fork timestamp.");
        return (parsed.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
    }
}
