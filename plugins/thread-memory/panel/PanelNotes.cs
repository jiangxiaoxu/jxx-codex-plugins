using System.Text.Json;
using System.Text.Json.Nodes;
using ThreadMemoryHook;

namespace ThreadMemoryPanel;

internal sealed record PanelNote(string ThreadId, string? Markdown, string? UpdatedAt,
    string? Id = null, string? Description = null, string? Body = null)
{
    internal JsonObject Result(bool? available, string? lastRead = null)
    {
        string? body = Body ?? Markdown;
        return new JsonObject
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
    }
}

internal static class PanelNotes
{
    internal static JsonObject ListTopics(string home, JsonElement args)
    {
        string thread = PanelFiles.ThreadId(SessionFiles.Property(args, "thread_id"));
        RequireMain(home, thread);
        JsonArray topics = [];
        try
        {
            foreach (var topic in TopicNotes.List(new HookStore(home), home, thread))
            {
                topics.Add((JsonNode)new JsonObject
                {
                    ["id"] = topic.Id,
                    ["description"] = topic.Description,
                    ["updated_at"] = PanelThreads.NoteTimestamp(topic.UpdatedUs),
                });
            }
        }
        catch (FileNotFoundException)
        {
            // A newly indexed main thread may not have a local rollout yet.
        }
        return new JsonObject { ["items"] = topics };
    }

    internal static JsonObject ReadTopic(string home, string thread, string noteId)
    {
        RequireMain(home, thread);
        var topic = TopicNotes.Read(new HookStore(home), home, thread, noteId) ?? throw NoteNotFound(noteId);
        return new PanelNote(thread, topic.Markdown, PanelThreads.NoteTimestamp(topic.UpdatedUs), topic.Id, topic.Description,
            topic.Body).Result(available: true);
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

    private static void RequireMain(string home, string thread)
    {
        if (!PanelThreads.IsVerifiedMain(home, thread))
            throw new TopicNotes.TopicException("thread_unavailable", "Topic notes require a verified main thread.");
    }

    private static TopicNotes.TopicException NoteNotFound(string id) =>
        new("note_not_found", $"Topic note '{id}' was not found.");
}
