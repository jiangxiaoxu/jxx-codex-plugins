using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ThreadMemoryHook;

internal static class TopicNotes
{
    internal const int MaxNoteBytes = 32 * 1024;

    internal sealed record Entry(string Id, string Description, long UpdatedUs, long SizeBytes);

    internal sealed record TopicNote(string Id, string Description, string Markdown, long UpdatedUs, long Revision = 0)
    {
        internal string Body => Markdown[ParseMarkdown(Markdown).BodyStart..];
    }

    internal sealed record WriteResult(TopicNote Note, bool Created);

    internal sealed class TopicException(string code, string message) : Exception(message)
    {
        internal string Code { get; } = code;
    }

    // Main and topic operations share the same fork initialization entry point.
    internal static IReadOnlyList<Entry> List(HookStore store, string home, string threadId,
        Func<string, JsonElement>? readHeader = null)
    {
        ThreadMemory.ReadForCli(store, home, threadId, readHeader ?? SessionFiles.ReadHeader, requireTopics: true);
        using var connection = store.OpenRead();
        if (connection is null)
            return [];

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT note_id, description, updated_us, length(CAST(markdown AS BLOB))
            FROM topic_revisions WHERE archived = 0 AND revision IN (
                SELECT MAX(revision) FROM topic_revisions WHERE thread_id = $thread GROUP BY note_id
            ) ORDER BY note_id
            """;
        command.Parameters.AddWithValue("$thread", threadId);
        using var rows = command.ExecuteReader();
        List<Entry> entries = [];
        while (rows.Read())
            entries.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt64(2), rows.GetInt64(3)));
        return entries;
    }

    internal static TopicNote? Read(HookStore store, string home, string threadId, string id,
        Func<string, JsonElement>? readHeader = null)
    {
        ValidateId(id);
        ThreadMemory.ReadForCli(store, home, threadId, readHeader ?? SessionFiles.ReadHeader, requireTopics: true);
        using var connection = store.OpenRead();
        if (connection is null)
            return null;

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT description, markdown, updated_us, revision FROM (
                SELECT description, markdown, updated_us, revision, archived FROM topic_revisions
                WHERE thread_id = $thread AND note_id = $note ORDER BY effective_us DESC, revision DESC LIMIT 1
            ) WHERE archived = 0
            """;
        command.Parameters.AddWithValue("$thread", threadId);
        command.Parameters.AddWithValue("$note", id);
        using var row = command.ExecuteReader();
        return row.Read() ? new(id, row.GetString(0), row.GetString(1), row.GetInt64(2), row.GetInt64(3)) : null;
    }

    internal static WriteResult Write(HookStore store, string home, string threadId, string id, string markdown,
        Func<string, JsonElement>? readHeader = null)
    {
        ValidateId(id);
        if (string.IsNullOrWhiteSpace(markdown))
            throw new TopicException("empty_note", "Note Markdown is empty.");
        if (Encoding.UTF8.GetByteCount(markdown) > MaxNoteBytes)
            throw new TopicException("note_too_large", "Topic note Markdown exceeds 32 KiB.");
        string description = ParseMarkdown(markdown).Description;

        ThreadMemory.ReadForCli(store, home, threadId, readHeader ?? SessionFiles.ReadHeader, requireTopics: true);
        using var connection = store.OpenWrite();
        using var transaction = connection.BeginTransaction(deferred: false);
        ThreadMemory.EnsureActive(connection, threadId, transaction);
        var current = ReadHead(connection, threadId, id, transaction);
        long updatedUs = HookStore.NowMicroseconds();
        long effectiveUs = Math.Max(updatedUs, current?.EffectiveUs ?? updatedUs);
        AppendRevision(connection, transaction, threadId, id, updatedUs, effectiveUs, description, markdown);
        MarkInitialized(connection, transaction, threadId);
        transaction.Commit();
        return new(new TopicNote(id, description, markdown, updatedUs), current is null or { Archived: true });
    }

    internal static bool Delete(HookStore store, string home, string threadId, string id,
        Func<string, JsonElement>? readHeader = null)
    {
        ValidateId(id);
        ThreadMemory.ReadForCli(store, home, threadId, readHeader ?? SessionFiles.ReadHeader, requireTopics: true);
        using var connection = store.OpenExisting(SqliteOpenMode.ReadWrite);
        if (connection is null)
            return false;

        using var transaction = connection.BeginTransaction(deferred: false);
        ThreadMemory.EnsureActive(connection, threadId, transaction);
        if (ReadHead(connection, threadId, id, transaction) is not { Archived: false } current)
            return false;

        long archivedUs = HookStore.NowMicroseconds();
        long effectiveUs = Math.Max(HookStore.NextForkMillisecond(archivedUs), current.EffectiveUs);
        AppendRevision(connection, transaction, threadId, id, archivedUs, effectiveUs, "", "", archived: true);
        transaction.Commit();
        return true;
    }

    private static void AppendRevision(SqliteConnection connection, SqliteTransaction transaction, string threadId,
        string id, long updatedUs, long effectiveUs, string description, string markdown, bool archived = false)
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO topic_revisions (thread_id, note_id, description, markdown, updated_us, effective_us, archived)
            VALUES ($thread, $note, $description, $markdown, $updated, $effective, $archived)
            """;
        insert.Parameters.AddWithValue("$thread", threadId);
        insert.Parameters.AddWithValue("$note", id);
        insert.Parameters.AddWithValue("$description", description);
        insert.Parameters.AddWithValue("$markdown", markdown);
        insert.Parameters.AddWithValue("$updated", updatedUs);
        insert.Parameters.AddWithValue("$effective", effectiveUs);
        insert.Parameters.AddWithValue("$archived", archived);
        insert.ExecuteNonQuery();
    }

    internal static bool IsInitialized(SqliteConnection connection, string threadId, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM topic_fork_initializations WHERE thread_id = $thread";
        command.Parameters.AddWithValue("$thread", threadId);
        return command.ExecuteScalar() is not null;
    }

    internal static void MarkInitialized(SqliteConnection connection, SqliteTransaction transaction, string threadId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO topic_fork_initializations (thread_id) VALUES ($thread) ON CONFLICT DO NOTHING
            """;
        command.Parameters.AddWithValue("$thread", threadId);
        command.ExecuteNonQuery();
    }

    internal static void CopySnapshot(SqliteConnection connection, SqliteTransaction transaction, string parent,
        string threadId, long cutoffUs)
    {
        using var copy = connection.CreateCommand();
        copy.Transaction = transaction;
        copy.CommandText = """
            INSERT INTO topic_revisions (thread_id, note_id, description, markdown, updated_us, effective_us)
            SELECT $child, note_id, description, markdown, updated_us, $cutoff
            FROM topic_revisions WHERE archived = 0 AND revision IN (
                SELECT MAX(revision) FROM topic_revisions
                WHERE thread_id = $thread AND effective_us <= $cutoff GROUP BY note_id
            )
            """;
        copy.Parameters.AddWithValue("$child", threadId);
        copy.Parameters.AddWithValue("$thread", parent);
        copy.Parameters.AddWithValue("$cutoff", cutoffUs);
        copy.ExecuteNonQuery();
    }

    private static (long EffectiveUs, bool Archived)? ReadHead(SqliteConnection connection,
        string threadId, string id, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT effective_us, archived FROM topic_revisions
            WHERE thread_id = $thread AND note_id = $note ORDER BY effective_us DESC, revision DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$thread", threadId);
        command.Parameters.AddWithValue("$note", id);
        using var row = command.ExecuteReader();
        return row.Read() ? (row.GetInt64(0), row.GetBoolean(1)) : null;
    }

    private static void ValidateId(string id)
    {
        if (id.Length is < 1 or > 64 || id == "main" || !IsAlphanumeric(id[0]) || !IsAlphanumeric(id[^1])
            || id.Any(character => character != '-' && !IsAlphanumeric(character)))
            throw new TopicException("invalid_note_id",
                "Use 1 to 64 lowercase ASCII letters, digits, or hyphens, with a letter or digit at both ends. 'main' is reserved.");

        static bool IsAlphanumeric(char character) => character is >= 'a' and <= 'z' or >= '0' and <= '9';
    }

    internal static (string Description, int BodyStart) ParseMarkdown(string markdown)
    {
        const string key = "description:";
        int position = 0;
        if (!TakeLine(markdown, ref position).SequenceEqual("---"))
            throw InvalidDescription();
        var field = TakeLine(markdown, ref position);
        if (!field.StartsWith(key, StringComparison.Ordinal) || field.Length <= key.Length
            || field[key.Length] is not (' ' or '\t') || !TakeLine(markdown, ref position).SequenceEqual("---"))
            throw InvalidDescription();

        var value = field[key.Length..].Trim();
        string description;
        if (value.StartsWith("\""))
        {
            try
            {
                using var parsed = JsonDocument.Parse(value.ToString());
                description = parsed.RootElement.GetString()!;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                throw InvalidDescription();
            }
        }
        else
        {
            description = value.ToString();
        }
        return (ValidateDescription(description), position);
    }

    private static ReadOnlySpan<char> TakeLine(string markdown, ref int start)
    {
        var rest = markdown.AsSpan(start);
        int end = rest.IndexOf('\n');
        start += end < 0 ? rest.Length : end + 1;
        if (end < 0)
            return rest;
        return rest[..(end > 0 && rest[end - 1] == '\r' ? end - 1 : end)];
    }

    private static string ValidateDescription(string description)
    {
        if (string.IsNullOrWhiteSpace(description)
            || description.Any(character => char.IsControl(character) || character is '\u2028' or '\u2029'))
            throw InvalidDescription();
        return description.Trim();
    }

    internal static TopicException InvalidDescription() => new("invalid_description",
        "Start the topic note with a three-line front matter block containing only a nonblank, single-line description.");
}
