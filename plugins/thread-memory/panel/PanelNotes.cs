using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ThreadMemoryHook;

namespace ThreadMemoryPanel;

internal sealed record PanelNote(string ThreadId, string? Markdown, string? UpdatedAt,
    string? Id = null, string? Description = null, string? Body = null)
{
    internal JsonObject Result(bool? available, string? lastRead = null, bool? hasTopics = null)
    {
        string? body = Body ?? Markdown;
        var result = new JsonObject
        {
            ["thread_id"] = ThreadId,
            ["note_id"] = Id,
            ["description"] = Description,
            ["summary"] = Markdown,
            ["markdown"] = Markdown,
            ["body"] = body,
            ["summary_html"] = string.IsNullOrEmpty(body) ? null : NoteMarkdown.Render(body),
            ["updated_at"] = UpdatedAt,
            ["note_available"] = available,
            ["last_read_at"] = lastRead,
        };
        if (hasTopics is bool topics)
            result["has_topics"] = topics;
        return result;
    }
}

internal static class PanelNotes
{
    private const string TopicsAtCutoff = """
        FROM topic_revisions AS topic
        WHERE topic.thread_id = $thread AND topic.archived = 0
          AND NOT EXISTS (SELECT 1 FROM cleared_threads WHERE thread_id = $thread)
          AND topic.revision = (
              SELECT latest.revision FROM topic_revisions AS latest
              WHERE latest.thread_id = topic.thread_id AND latest.note_id = topic.note_id
                AND latest.effective_us <= $cutoff
              ORDER BY latest.effective_us DESC, latest.revision DESC LIMIT 1
          )
        """;

    internal static JsonObject ListTopics(string home, JsonElement args)
    {
        string thread = PanelFiles.ThreadId(SessionFiles.Property(args, "thread_id"));
        string? fork = PanelThreads.FromFork(args);
        JsonArray topics = [];
        foreach (var topic in TopicDirectory(home, thread, fork))
        {
            topics.Add((JsonNode)new JsonObject
            {
                ["id"] = topic.Id,
                ["description"] = topic.Description,
                ["updated_at"] = PanelThreads.NoteTimestamp(topic.UpdatedUs),
            });
        }
        return new JsonObject { ["items"] = topics };
    }

    private static IReadOnlyList<TopicNotes.Entry> TopicDirectory(string home, string thread, string? fork)
    {
        var store = new HookStore(home);
        if (fork is null)
        {
            RequireOwner(home, thread);
            try
            {
                return TopicNotes.List(store, home, thread);
            }
            catch (FileNotFoundException)
            {
                // A newly indexed thread may not have a local rollout yet.
                return [];
            }
        }

        if (PanelThreads.HistoricalCutoff(home, thread, fork) is not long cutoff)
            return [];
        using var connection = store.OpenRead();
        if (connection is null)
            return [];
        using var command = TopicQuery(connection, thread, cutoff, "note_id, description, updated_us, length(CAST(markdown AS BLOB))");
        command.CommandText += "\nORDER BY note_id";
        using var rows = command.ExecuteReader();
        List<TopicNotes.Entry> entries = [];
        while (rows.Read())
            entries.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt64(2), rows.GetInt64(3)));
        return entries;
    }

    internal static JsonObject ReadTopic(string home, string thread, string noteId, string? fork)
    {
        var store = new HookStore(home);
        TopicNotes.TopicNote? topic;
        if (fork is null)
        {
            RequireOwner(home, thread);
            topic = TopicNotes.Read(store, home, thread, noteId);
        }
        else
        {
            if (PanelThreads.HistoricalCutoff(home, thread, fork) is not long cutoff)
                throw NoteNotFound(noteId);
            using var connection = store.OpenRead();
            if (connection is null)
                throw NoteNotFound(noteId);
            using var command = TopicQuery(connection, thread, cutoff, "description, markdown, updated_us");
            command.CommandText += "\nAND topic.note_id = $note";
            command.Parameters.AddWithValue("$note", noteId);
            using var row = command.ExecuteReader();
            topic = row.Read() ? new(noteId, row.GetString(0), row.GetString(1), row.GetInt64(2)) : null;
        }
        if (topic is null)
            throw NoteNotFound(noteId);
        string? lastRead = fork is null && TopicReads.LastReadAt(store, thread, topic) is long readAt
            ? HookStore.FormatTimestamp(readAt) : null;
        return new PanelNote(thread, topic.Markdown, PanelThreads.NoteTimestamp(topic.UpdatedUs), topic.Id, topic.Description,
            topic.Body).Result(available: true, lastRead: lastRead);
    }

    internal static long? LatestTopicTime(SqliteConnection connection, string thread, long cutoff = long.MaxValue)
    {
        using var command = TopicQuery(connection, thread, cutoff, "MAX(updated_us)");
        return command.ExecuteScalar() is long updated ? updated : null;
    }

    private static SqliteCommand TopicQuery(SqliteConnection connection, string thread, long cutoff, string projection)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"SELECT {projection}\n{TopicsAtCutoff}";
        command.Parameters.AddWithValue("$thread", thread);
        command.Parameters.AddWithValue("$cutoff", cutoff);
        return command;
    }

    internal static string? NoteId(JsonElement args)
    {
        var id = SessionFiles.Property(args, "note_id");
        return id.ValueKind switch
        {
            JsonValueKind.Undefined => null,
            JsonValueKind.String => id.GetString(),
            _ => throw new ArgumentException("Expected a topic note ID."),
        };
    }

    private static void RequireOwner(string home, string thread)
    {
        if (!PanelThreads.IsVerifiedMain(home, thread) && PanelThreads.IsVerifiedChild(home, thread) is not true)
            throw new TopicNotes.TopicException("thread_unavailable", "Topic notes require a verified main thread or subagent.");
    }

    private static TopicNotes.TopicException NoteNotFound(string id) =>
        new("note_not_found", $"Topic note '{id}' was not found.");
}
