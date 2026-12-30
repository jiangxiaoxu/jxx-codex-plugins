using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZstdSharp;

namespace ThreadTree;

internal static class Notifications
{
    private const int MaxItems = 40_000;
    private const int MaxLineBytes = 32 * 1024 * 1024;

    internal static JsonObject Read(string home, string path, string rootId, string agentId, string recipient, long through)
    {
        var tools = new ActivityChanges(recipient, through);
        JsonArray items = [];
        HashSet<Guid> seen = [];
        bool partial = false, waitingForSettings = false;
        long start = 0;

        void Observe(JsonElement row)
        {
            var payload = Field(row, "payload");
            var type = Text(row, "type");
            if (type is null || payload.ValueKind != JsonValueKind.Object)
            {
                partial = true;
                return;
            }
            if (type == "session_meta")
            {
                partial |= waitingForSettings;
                start = Present(payload, "subagent_history_start_ordinal")
                    ? Field(payload, "subagent_history_start_ordinal").GetInt64() : 0;
                waitingForSettings = start == 0 && Present(payload, "forked_from_id") && !Present(payload, "history_base");
                return;
            }
            // A copied legacy fork keeps its parent's settings until its own settings record.
            if (waitingForSettings)
            {
                if (type == "event_msg" && Text(payload, "type") == "thread_settings_applied"
                    && Text(payload, "thread_id") == agentId)
                    waitingForSettings = false;
                return;
            }
            if (Field(Field(row, "metadata"), "inherited_user_message").ValueKind == JsonValueKind.True)
                return;
            if (start > 0)
            {
                var ordinal = Field(row, "ordinal");
                if (ordinal.ValueKind != JsonValueKind.Number || !ordinal.TryGetInt64(out long position))
                {
                    partial = true;
                    return;
                }
                if (position < start) return;
            }

            if (tools.Changes.Count < MaxItems) tools.Observe(row);
            else partial = true;
            if (type != "response_item" || Text(payload, "type") != "agent_message"
                || Text(payload, "recipient") != recipient)
                return;
            var content = Field(payload, "content");
            if (content.ValueKind != JsonValueKind.Array || content.GetArrayLength() != 1
                || Text(content[0], "type") != "input_text" || Text(content[0], "text") is not string text
                || !text.StartsWith("Message Type: CHANNEL_POST\n", StringComparison.Ordinal))
                return;
            if (!TryPost(text, Text(payload, "author"), out var id, out var thread)
                || Field(row, "timestamp") is not { ValueKind: JsonValueKind.String } date
                || !date.TryGetDateTimeOffset(out var timestamp))
            {
                partial = true;
                return;
            }
            long receivedAt = timestamp.ToUnixTimeMilliseconds();
            if (receivedAt > through || seen.Contains(id)) return;
            if (items.Count == MaxItems)
            {
                partial = true;
                return;
            }
            seen.Add(id);
            items.Add((JsonNode)new JsonObject
            {
                ["id"] = id.ToString(), ["threadId"] = thread.ToString(), ["receivedAt"] = receivedAt,
            });
        }

        try
        {
            bool incomplete = ActivityPages.Read(home, path, rootId, agentId, recipient, Observe);
            tools.Finish();
            var result = new JsonObject
            {
                ["partial"] = partial || incomplete || waitingForSettings || tools.Partial,
                ["items"] = items, ["changes"] = tools.Changes,
            };
            if (tools.Unconfirmed.Count > 0) result["unconfirmed"] = tools.Unconfirmed;
            if (tools.Reads.Count > 0) result["reads"] = tools.Reads;
            return result;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ZstdException or JsonException or InvalidOperationException or FormatException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException("Cannot read or verify this agent's current rollout. Refresh and try again.", error);
        }
    }

    internal static JsonElement Header(JsonElement row, string rootId, string agentId, string recipient)
    {
        var meta = Field(row, "payload");
        if (Text(row, "type") != "session_meta" || Text(meta, "id") != agentId
            || (Present(meta, "session_id") && Text(meta, "session_id") != rootId)
            || (Present(meta, "agent_path") && Text(meta, "agent_path") != recipient))
            throw new InvalidDataException();
        if (Present(meta, "subagent_history_start_ordinal")
            && (Field(meta, "subagent_history_start_ordinal") is not { ValueKind: JsonValueKind.Number } value
                || !value.TryGetInt64(out long start) || start < 1))
            throw new InvalidDataException();
        return meta;
    }

    private static bool TryPost(string text, string? author, out Guid id, out Guid thread)
    {
        id = thread = default;
        // Match the PostPreview envelope at the start only. A preview can quote other notifications.
        string[] lines = text.Split('\n', 7);
        return lines.Length == 7 && author is { Length: > 1 } && author.StartsWith('/')
            && lines[1] == "Sender: " + author && lines[2].StartsWith("Channel: ", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(lines[2][9..]) && lines[5] == "Payload:"
            && ReadId(lines[3], "Message ID: ", out id) && ReadId(lines[4], "Thread ID: ", out thread);
    }

    private static bool ReadId(string line, string prefix, out Guid id)
    {
        id = default;
        return line.Length == prefix.Length + 36 && line.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(line.AsSpan(prefix.Length), "D", out id);
    }

    internal static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    internal static bool Present(JsonElement obj, string name) =>
        Field(obj, name).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    internal static string? Text(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static Stream Open(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            return path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
                ? new DecompressionStream(file, leaveOpen: false) : file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    // Borrow UTF-8 lines, including LF, until the next read. Drain oversize records without retaining them.
    internal static IEnumerable<ReadOnlyMemory<byte>> Lines(Stream stream, long? endByteOffset = null)
    {
        byte[] buffer = new byte[64 * 1024];
        ArrayBufferWriter<byte>? prefix = null;
        bool oversized = false;
        int count;
        long left = endByteOffset ?? long.MaxValue;
        while (left > 0 && (count = stream.Read(buffer, 0, (int)Math.Min(left, buffer.Length))) != 0)
        {
            left -= count;
            var remaining = buffer.AsMemory(0, count);
            while (!remaining.IsEmpty)
            {
                int newline = remaining.Span.IndexOf((byte)'\n');
                var part = newline < 0 ? remaining : remaining[..(newline + 1)];
                oversized |= (prefix?.WrittenCount ?? 0) + part.Length > MaxLineBytes;
                if (!oversized && (prefix is not null || newline < 0))
                    (prefix ??= new ArrayBufferWriter<byte>()).Write(part.Span);
                if (newline < 0) break;
                yield return oversized ? ReadOnlyMemory<byte>.Empty : prefix?.WrittenMemory ?? part;
                prefix = null;
                oversized = false;
                remaining = remaining[(newline + 1)..];
            }
        }
        if (oversized || prefix is not null)
            yield return oversized ? ReadOnlyMemory<byte>.Empty : prefix!.WrittenMemory;
    }
}
