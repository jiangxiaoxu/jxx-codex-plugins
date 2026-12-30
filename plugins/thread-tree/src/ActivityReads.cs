using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static ThreadTree.Notifications;

namespace ThreadTree;

internal sealed partial class ActivityChanges
{
    // A single read_thread can return 51 posts, each producing a separate event.
    private const int MaxReads = 10_000;
    private int readRequests;
    internal JsonArray Reads { get; } = [];

    private readonly record struct ReadTarget(bool Thread, Guid Id, int Offset);
    private readonly record struct Content(Guid Id, Guid Thread, string Channel, int Offset, bool Partial);

    // Only pair literal, flat arguments. Never evaluate JavaScript or search the
    // rest of the script for an ID that might belong to a different operation.
    private void ExpectCodeRead(Call call, bool thread, ReadOnlySpan<char> code)
    {
        var args = code[(code.IndexOf('(') + 1)..].TrimStart();
        int end = args[..Math.Min(args.Length, 2048)].IndexOf('}');
        if (end < 0 || !args[(end + 1)..].TrimStart().StartsWith(")"))
        {
            incomplete = true;
            return;
        }
        ExpectRead(call, thread, args[..(end + 1)]);
    }

    private void ExpectRead(Call call, bool thread, ReadOnlySpan<char> args)
    {
        if (readRequests >= MaxReads || ParseTarget(args, thread) is not { } target)
        {
            incomplete = true;
            return;
        }
        readRequests++;
        var reads = call.Reads ??= [];
        reads[target] = reads.GetValueOrDefault(target) + 1;
    }

    private static ReadTarget? ParseTarget(ReadOnlySpan<char> args, bool thread)
    {
        if (args.Length < 2 || args[0] != '{' || args[^1] != '}') return null;
        var fields = args[1..^1].Trim().TrimEnd(',');
        Guid? id = null;
        int? offset = null;
        foreach (var range in fields.Split(','))
        {
            var pair = fields[range];
            int colon = pair.IndexOf(':');
            if (colon <= 0) return null;
            var key = pair[..colon].Trim();
            var value = pair[(colon + 1)..].Trim();
            if (Quoted(key)) key = key[1..^1];
            if (key.SequenceEqual(thread ? "thread_id" : "message_id"))
            {
                if (id is not null || !Quoted(value) || !Guid.TryParseExact(value[1..^1], "D", out Guid guid))
                    return null;
                id = guid;
            }
            else if (!thread && key is "offset_chars")
            {
                if (offset is not null || !int.TryParse(value, NumberStyles.None, null, out int start)) return null;
                offset = start;
            }
            else if (!(thread ? key is "limit" or "cursor" or "max_chars_per_post" : key is "limit_chars"))
                return null;
        }
        return id is Guid matched ? new ReadTarget(thread, matched, offset ?? 0) : null;
    }

    private static bool Quoted(ReadOnlySpan<char> value) =>
        value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0];

    private void RecordRead(Dictionary<ReadTarget, int> requests, long at, JsonElement result)
    {
        bool thread = result.TryGetProperty("root_post", out var root);
        if (ReadContent(thread ? root : result, thread, at) is not { } first) return;
        var target = new ReadTarget(thread, first.Id, first.Offset);
        if (!requests.TryGetValue(target, out int count)) return;
        List<Content> posts = [first];
        if (thread)
        {
            // Only a ThreadPage includes the root and this page of replies. A
            // search, thread listing or quoted notification has a different shape.
            if (first.Id != first.Thread || result.GetPropertyCount() != 5
                || Field(result, "results") is not { ValueKind: JsonValueKind.Array } replies
                || replies.GetArrayLength() > 50 || Number(result, "n_returned") != replies.GetArrayLength()
                || Field(result, "has_more").ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || Field(result, "next_cursor").ValueKind !=
                    (Field(result, "has_more").GetBoolean() ? JsonValueKind.String : JsonValueKind.Null)) return;
            HashSet<Guid> ids = [first.Id];
            foreach (var reply in replies.EnumerateArray())
            {
                if (ReadContent(reply, true, at) is not { } post || post.Thread != first.Thread
                    || post.Channel != first.Channel || !ids.Add(post.Id)) return;
                posts.Add(post);
            }
        }
        if (count == 1) requests.Remove(target);
        else requests[target] = count - 1;
        foreach (var post in posts)
        {
            if (Reads.Count >= MaxReads)
            {
                incomplete = true;
                return;
            }
            Reads.Add((JsonNode)new JsonObject
            {
                ["at"] = at, ["id"] = post.Id.ToString(), ["threadId"] = post.Thread.ToString(),
                ["source"] = thread ? "thread" : "post", ["partial"] = post.Partial,
            });
        }
    }

    private static Content? ReadContent(JsonElement value, bool preview, long at)
    {
        if (value.ValueKind != JsonValueKind.Object || value.GetPropertyCount() != 8
            || Field(value, "message_id") is not { ValueKind: JsonValueKind.String } message || !message.TryGetGuid(out var id)
            || !ReadThread(value, out var thread) || thread is null
            || Text(value, "channel_name") is not string channel || string.IsNullOrWhiteSpace(channel)
            || Text(value, "author") is not string author || !AbsoluteAgent(author)
            || Field(value, "created_at") is not { ValueKind: JsonValueKind.String } date
            || !date.TryGetDateTimeOffset(out var created) || created.ToUnixTimeMilliseconds() > at
            || Text(value, preview ? "text_preview" : "text") is not { Length: > 0 } text
            || Number(value, "n_chars") is not int total) return null;
        // Board offsets count Unicode scalars. The last slice can reach n_chars
        // without containing the start of the post.
        int length = text.EnumerateRunes().Count();
        if (length > total) return null;
        int offset = 0;
        if (preview)
        {
            if (Field(value, "truncated").ValueKind != (length < total ? JsonValueKind.True : JsonValueKind.False))
                return null;
        }
        else
        {
            if (Number(value, "next_offset_chars") is not int end || end > total || end < length) return null;
            offset = end - length;
        }
        return new Content(id, thread.Value, channel, offset, length < total);
    }

    private static int? Number(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out int value) ? value : null;
}
