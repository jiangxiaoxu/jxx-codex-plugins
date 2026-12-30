using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace ThreadTree;

internal static class Board
{
    // JavaScript Date supports 100 million days either side of the Unix epoch.
    private const long MaxDateMicros = 100_000_000L * TimeSpan.MicrosecondsPerDay;

    private static JsonObject Result(string state, JsonArray? channels = null, JsonArray? posts = null) =>
        new() { ["state"] = state, ["channels"] = channels ?? [], ["posts"] = posts ?? [] };

    internal static JsonObject Read(string directory, JsonArray roots)
    {
        string database = Path.Combine(directory, "agent_message_board_1.sqlite");
        if (!File.Exists(database))
            return Result("missing");

        try
        {
            using var connection = ThreadIndex.ReadOnlyConnection(database);
            connection.Open();
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var channelFields = ThreadIndex.Columns(command, "channels");
            string ChannelField(string name) => channelFields.Contains(name) ? name : "NULL";
            var fields = ThreadIndex.Columns(command, "posts");
            string caller = fields.Contains("request_id") ? "substr(request_id, 1, 37)" : "NULL";
            string request = fields.Contains("request") ? "request" : "NULL";
            command.CommandText = $"""
                SELECT name, {ChannelField("description")}, {ChannelField("timestamp")}, {ChannelField("author")}
                FROM channels
                WHERE board = $board AND NOT EXISTS (SELECT 1 FROM deleted_boards WHERE board = $board)
                ORDER BY name;
                SELECT id, root, channel, author, timestamp, payload, {caller}, {request} FROM posts
                WHERE board = $board AND NOT EXISTS (SELECT 1 FROM deleted_boards WHERE board = $board)
                ORDER BY timestamp, seq;
                """;
            var board = command.Parameters.Add("$board", SqliteType.Text);
            JsonArray channels = [], posts = [];
            bool complete = true;
            long bytes = 0;
            foreach (var root in roots)
            {
                // The board session is identified by the root thread, never by a child or its path.
                string rootId = root!["id"]!.GetValue<string>();
                board.Value = rootId;
                using var reader = command.ExecuteReader();
                HashSet<string> names = [];
                while (reader.Read())
                {
                    if (reader.GetValue(0) is not string { Length: > 0 } name || !names.Add(name))
                    {
                        complete = false;
                        continue;
                    }
                    var channel = new JsonObject
                    {
                        ["rootId"] = rootId, ["name"] = name, ["description"] = reader.GetValue(1) as string ?? "",
                    };
                    if (reader.GetValue(2) is long timestamp && timestamp is >= -MaxDateMicros and <= MaxDateMicros)
                        channel["createdAt"] = timestamp / 1000;
                    if (reader.GetValue(3) is string author && author.StartsWith('/'))
                        channel["author"] = author;
                    channels.Add((JsonNode)channel);
                }

                reader.NextResult();
                HashSet<string> seen = [];
                HashSet<(string Channel, string Id)> topics = [];
                List<(string Channel, string Topic, JsonObject Post)> rows = [];
                while (reader.Read())
                {
                    if (reader.GetValue(0) is not string { Length: > 0 } id ||
                        reader.GetValue(1) is not string { Length: > 0 } topic ||
                        reader.GetValue(2) is not string channel || !names.Contains(channel) ||
                        reader.GetValue(3) is not string author || !author.StartsWith('/') ||
                        reader.GetValue(4) is not long timestamp || timestamp is < -MaxDateMicros or > MaxDateMicros ||
                        reader.GetValue(5) is not string payload || Text(payload) is not string text || !seen.Add(id))
                    {
                        complete = false;
                        continue;
                    }
                    // Stop materializing oversize boards early. The host checks the full encoded snapshot.
                    bytes += Encoding.UTF8.GetByteCount(text);
                    if (bytes > Panel.MaxSnapshotBytes)
                        return Result("tooLarge");
                    if (id == topic)
                        topics.Add((channel, id));
                    var post = new JsonObject
                    {
                        ["rootId"] = rootId, ["id"] = id, ["threadId"] = topic,
                        ["channel"] = channel, ["author"] = author, ["createdAt"] = timestamp / 1000, ["text"] = text,
                    };
                    // Codex prefixes each request ID with the caller's thread UUID and a colon.
                    if (reader.GetValue(6) is string { Length: 37 } prefix && prefix[36] == ':' &&
                        Guid.TryParseExact(prefix.AsSpan(0, 36), "D", out var authorId))
                        post["authorId"] = authorId.ToString();
                    if (reader.GetValue(7) is string body)
                        ReadRequest(body, post);
                    rows.Add((channel, topic, post));
                }
                // Clock corrections can put a reply before its parent in timestamp order.
                foreach (var row in rows)
                    if (topics.Contains((row.Channel, row.Topic)))
                        posts.Add((JsonNode)row.Post);
                    else
                        complete = false;
            }
            var result = Result(complete ? "ok" : "partial", channels, posts);
            if (Subscriptions(command, roots, "subscriptions") is JsonArray subscriptions)
                result["subscriptions"] = subscriptions;
            if (Subscriptions(command, roots, "subscription_opt_outs") is JsonArray optOuts)
                result["optOuts"] = optOuts;
            transaction.Commit();
            return result;
        }
        catch (SqliteException)
        {
            return Result("unavailable");
        }
    }

    // One indexed pass per board covers all agents, including subscribers who never posted.
    private static JsonArray? Subscriptions(SqliteCommand command, JsonArray roots, string table)
    {
        try
        {
            command.CommandText = $"""
                SELECT target, agent FROM {table}
                WHERE board = $board AND NOT EXISTS (SELECT 1 FROM deleted_boards WHERE board = $board)
                """;
            command.Prepare();
            JsonArray subscriptions = [];
            foreach (var root in roots)
            {
                string rootId = root!["id"]!.GetValue<string>();
                command.Parameters["$board"].Value = rootId;
                using var reader = command.ExecuteReader();
                Dictionary<Guid, (SortedSet<string> Channels, SortedSet<string> Threads)> targets = [];
                while (reader.Read())
                {
                    if (reader.GetValue(1) is not string agent || !Guid.TryParseExact(agent, "D", out var id) ||
                        reader.GetValue(0) is not string target || SubscriptionTarget(target) is not { } item)
                        continue;
                    if (!targets.TryGetValue(id, out var lists))
                        targets[id] = lists = (new(StringComparer.Ordinal), new(StringComparer.Ordinal));
                    (item.IsChannel ? lists.Channels : lists.Threads).Add(item.Value);
                }
                foreach (var (agent, lists) in targets)
                    subscriptions.Add((JsonNode)new JsonObject
                    {
                        ["rootId"] = rootId, ["agentId"] = agent.ToString(),
                        ["channels"] = new JsonArray(lists.Channels.Select(s => (JsonNode?)s).ToArray()),
                        ["threads"] = new JsonArray(lists.Threads.Select(s => (JsonNode?)s).ToArray()),
                    });
            }
            return subscriptions;
        }
        catch (SqliteException)
        {
            // Older or incompatible subscription tables must not hide the discussions.
            return null;
        }
    }

    private static (bool IsChannel, string Value)? SubscriptionTarget(string target)
    {
        try
        {
            using var document = JsonDocument.Parse(target);
            var value = document.RootElement;
            if (value.ValueKind != JsonValueKind.Object || value.GetPropertyCount() != 1)
                return null;
            if (value.TryGetProperty("Channel", out var name) && name.ValueKind == JsonValueKind.String &&
                name.GetString() is { Length: > 0 } channel)
                return (true, channel);
            if (value.TryGetProperty("Thread", out var thread) && thread.ValueKind == JsonValueKind.String &&
                thread.TryGetGuid(out var topic))
                return (false, topic.ToString());
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { }
        return null;
    }

    // A discussion with no named recipients is distinct from an unknown or silent append request.
    private static void ReadRequest(string request, JsonObject post)
    {
        try
        {
            using var document = JsonDocument.Parse(request);
            var value = document.RootElement;
            if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 2 &&
                value[0].ValueKind == JsonValueKind.String && value[0].ValueEquals("append") &&
                value[1].ValueKind == JsonValueKind.Object)
            {
                post["silent"] = true;
                return;
            }
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("agents_to_notify", out var recipients)
                || recipients.ValueKind != JsonValueKind.Array)
                return;
            JsonArray paths = [];
            foreach (var item in recipients.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not string path ||
                    !(path is "/root" or "/morpheus" || (path.StartsWith("/root/", StringComparison.Ordinal) && path.Length > 6)))
                    return;
                paths.Add((JsonNode?)path);
            }
            post["notifiedPaths"] = paths;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { }
    }

    private static string? Text(string payload)
    {
        // The indexed body_search is case-folded. Only the stored payload preserves the original text.
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("text", out var text)
                && text.ValueKind == JsonValueKind.String)
                return text.GetString();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { }
        return null;
    }
}
