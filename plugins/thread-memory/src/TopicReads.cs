using Microsoft.Data.Sqlite;

namespace ThreadMemoryHook;

internal static class TopicReads
{
    internal static void Record(HookStore store, string threadId, TopicNotes.TopicNote topic)
    {
        long timestamp = HookStore.NowMicroseconds();
        try
        {
            using var connection = store.OpenExisting(SqliteOpenMode.ReadWrite);
            if (connection is null)
                return;
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS topic_reads (
                    thread_id TEXT NOT NULL,
                    note_id TEXT NOT NULL,
                    archive_revision INTEGER NOT NULL,
                    last_read_us INTEGER NOT NULL,
                    PRIMARY KEY (thread_id, note_id)
                ) WITHOUT ROWID
                """;
            command.ExecuteNonQuery();

            // An archive ends the topic's lifetime even when the same ID is reused.
            // Verify the delivered revision and its lifetime within the upsert itself.
            command.CommandText = """
                WITH latest_archive AS (
                    SELECT COALESCE(MAX(revision), 0) AS revision
                    FROM topic_revisions WHERE thread_id = $thread AND note_id = $note AND archived = 1
                )
                INSERT INTO topic_reads (thread_id, note_id, archive_revision, last_read_us)
                SELECT $thread, $note, latest_archive.revision, $timestamp FROM latest_archive
                WHERE latest_archive.revision < $revision AND EXISTS (
                    SELECT 1 FROM topic_revisions WHERE revision = $revision
                        AND thread_id = $thread AND note_id = $note AND archived = 0
                )
                ON CONFLICT(thread_id, note_id) DO UPDATE SET
                    last_read_us = CASE WHEN topic_reads.archive_revision = excluded.archive_revision
                        THEN MAX(topic_reads.last_read_us, excluded.last_read_us) ELSE excluded.last_read_us END,
                    archive_revision = excluded.archive_revision
                """;
            command.Parameters.AddWithValue("$thread", threadId);
            command.Parameters.AddWithValue("$note", topic.Id);
            command.Parameters.AddWithValue("$revision", topic.Revision);
            command.Parameters.AddWithValue("$timestamp", timestamp);
            command.ExecuteNonQuery();
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            // A storage failure must not invalidate an already delivered note.
        }
    }

    internal static long? LastReadAt(HookStore store, string threadId, TopicNotes.TopicNote topic)
    {
        using var connection = store.OpenRead();
        if (connection is null)
            return null;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'topic_reads'";
        if (command.ExecuteScalar() is null)
            return null;

        command.CommandText = """
            SELECT last_read_us FROM topic_reads
            WHERE thread_id = $thread AND note_id = $note AND archive_revision = (
                SELECT COALESCE(MAX(revision), 0) FROM topic_revisions
                WHERE thread_id = $thread AND note_id = $note AND archived = 1 AND revision < $revision
            )
            """;
        command.Parameters.AddWithValue("$thread", threadId);
        command.Parameters.AddWithValue("$note", topic.Id);
        command.Parameters.AddWithValue("$revision", topic.Revision);
        return command.ExecuteScalar() is long timestamp ? timestamp : null;
    }
}
