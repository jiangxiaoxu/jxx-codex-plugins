using System.Text.Json.Nodes;

namespace ThreadErrorRecovery;

internal sealed partial class Watcher
{
    private readonly Statistics statistics;

    private void Count(string thread, string? turn, JsonObject? identity = null, long? completedAt = null, long? observedAt = null)
    {
        try { statistics.Record(thread, turn, identity, completedAt, observedAt); }
        catch (Exception error)
        {
            report("error", thread, $"Could not save statistics ({error.GetType().Name}).");
        }
    }

    private static async Task<JsonObject?> ReadThreadAsync(WatcherConnection server, string thread, CancellationToken stop)
    {
        var result = await server.RequestAsync("thread/read", new JsonObject { ["threadId"] = thread }, stop);
        return result["thread"] is JsonObject info && Text(info["id"]) == thread ? info : null;
    }

    private static JsonObject? Spawn(JsonObject info) =>
        ((info["source"] as JsonObject)?["subAgent"] as JsonObject)?["thread_spawn"] as JsonObject;

    private static string? Parent(JsonObject info) =>
        Text(info["parentThreadId"]) ?? Text(Spawn(info)?["parent_thread_id"]);

    private static bool IsAgent(JsonObject info) => Parent(info) != null ||
        (info["source"] as JsonObject)?["subAgent"] != null || info["agentNickname"] != null ||
        info["agentRole"] != null || Text(info["threadSource"]) == "subagent";

    private static JsonObject MainIdentity(string thread, JsonObject info) => new()
    {
        ["rootId"] = thread, ["chatName"] = Text(info["name"]), ["name"] = Text(info["name"]), ["kind"] = "main",
    };

    private readonly Dictionary<string, (string Root, string? Title, long Until)> parents = new();

    private async Task<JsonObject> AgentIdentityAsync(WatcherConnection server, string thread,
        JsonObject info, CancellationToken stop)
    {
        var spawn = Spawn(info);
        string? path = Text(info["agentPath"]) ?? Text(spawn?["agent_path"]);
        string? name = Text(info["agentNickname"]) ?? Text(spawn?["agent_nickname"]) ??
            Text(info["name"]) ?? Text(info["agentRole"]) ?? Text(spawn?["agent_role"]);
        string root = thread;
        string? title = null;
        var seen = new HashSet<string> { thread };
        long startedAt = Now;
        while (Now - startedAt < 1500 && Parent(info) is string parent && IsThread(parent) && seen.Count <= 16 && seen.Add(parent))
        {
            root = parent;
            if (parents.TryGetValue(parent, out var cached) && cached.Until > Now)
            {
                root = cached.Root;
                title = cached.Title;
                break;
            }
            JsonObject? next;
            try { next = await ReadThreadAsync(server, parent, stop); }
            catch (WatcherConnection.Rejected) { break; }
            if (next == null) break;
            info = next;
            if (!IsAgent(info))
            {
                title = Text(info["name"]);
                if (parents.Count >= 256) parents.Clear();
                foreach (var id in seen)
                    if (id != thread) parents[id] = (root, title, Now + 30_000);
                break;
            }
        }
        return new JsonObject
        {
            ["rootId"] = root, ["chatName"] = title, ["name"] = name, ["agentPath"] = path, ["kind"] = "subagent",
        };
    }
}
