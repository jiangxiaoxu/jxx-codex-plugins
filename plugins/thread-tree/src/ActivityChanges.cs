using System.Text.Json;
using System.Text.Json.Nodes;
using static ThreadTree.Notifications;

namespace ThreadTree;

internal sealed class ActivityChanges(string recipient, long through)
{
    // Keep the pairing across history pages, but never retain the script or output body.
    private sealed record Call(int Subscribe, int Unsubscribe, string? Target = null,
        string? Channel = null, Guid? Thread = null)
    {
        internal int Subscribed, Unsubscribed;
        internal long? RequestedAt;
    }

    private readonly Dictionary<string, Call> pending = [];
    private bool incomplete;
    internal JsonArray Changes { get; } = [];
    internal JsonArray Unconfirmed { get; } = [];
    internal bool Partial => incomplete || pending.Count != 0;

    internal void Finish()
    {
        foreach (var call in pending.Values) CheckResult(call);
    }

    // A script can mention several operations, including ones it never ran. Keep a
    // single diagnostic per script, separate from actual state changes.
    private void CheckResult(Call call)
    {
        bool subscribe = call.Subscribed < call.Subscribe;
        bool unsubscribe = call.Unsubscribed < call.Unsubscribe;
        if (!subscribe && !unsubscribe) return;
        incomplete = true;
        if (call.RequestedAt is not long at || Unconfirmed.Count >= 40_000) return;
        Unconfirmed.Add((JsonNode)new JsonObject
        {
            ["at"] = at, ["subscribe"] = subscribe, ["unsubscribe"] = unsubscribe,
        });
    }

    internal void Observe(JsonElement row)
    {
        if (Text(row, "type") != "response_item") return;
        var payload = Field(row, "payload");
        var id = Text(payload, "call_id");
        var type = Text(payload, "type");
        if (type is "custom_tool_call" or "function_call")
        {
            if (id is { Length: > 0 } && pending.Remove(id, out var previous)) CheckResult(previous);
            if (Request(payload, type) is not { } call) return;
            if (Field(row, "timestamp") is { ValueKind: JsonValueKind.String } time
                && time.TryGetDateTimeOffset(out var start))
            {
                if (start.ToUnixTimeMilliseconds() > through) return;
                call.RequestedAt = start.ToUnixTimeMilliseconds();
            }
            if (string.IsNullOrEmpty(id)) CheckResult(call);
            else pending[id] = call;
            return;
        }
        if (type is not ("custom_tool_call_output" or "function_call_output")
            || id is null || !pending.TryGetValue(id, out var request)
            || (type == "function_call_output") != (request.Target is not null)) return;
        pending.Remove(id);
        var output = Field(payload, "output");
        if (output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
                if (Text(item, "type") == "input_text")
                    Record(request, row, Text(item, "text"));
        }
        else if (output.ValueKind == JsonValueKind.String)
            Record(request, row, output.GetString());
        // A yielded, truncated or unprinted result cannot establish the remaining operations.
        CheckResult(request);
    }

    private Call? Request(JsonElement payload, string type)
    {
        var name = Text(payload, "name");
        if (type == "custom_tool_call")
        {
            // Code mode can run several tools in a cell. Its input identifies candidate
            // operations only. All event fields must come from a separate result object.
            if (name != "exec" || Text(payload, "input") is not string input) return null;
            return CodeOperations(input);
        }
        if (Text(payload, "namespace") != "collaboration" || name is not ("subscribe" or "unsubscribe")
            || Text(payload, "arguments") is not string arguments) return null;
        using var document = JsonDocument.Parse(arguments);
        var args = document.RootElement;
        string? channel = Text(args, "channel_name");
        if (!ReadThread(args, out var thread) || (channel is null) == (thread is null)) return null;
        string target = Text(args, "target_agent") ?? recipient;
        if (!target.StartsWith('/')) target = recipient + "/" + target;
        return new Call(name == "subscribe" ? 1 : 0, name == "unsubscribe" ? 1 : 0, target, channel, thread);
    }

    private static Call? CodeOperations(ReadOnlySpan<char> input)
    {
        if (!input.Contains("tools.collaboration__", StringComparison.Ordinal)) return null;
        int subscribe = 0, unsubscribe = 0;
        // A quoted example or a comment can mention exactly the same tool names.
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c is '"' or '\'' or '\u0060')
            {
                while (++i < input.Length && input[i] != c)
                    if (input[i] == '\\') i++;
            }
            else if (input[i..].StartsWith("//"))
            {
                while (i < input.Length && input[i] != '\n') i++;
            }
            else if (input[i..].StartsWith("/*"))
            {
                int end = input[(i + 2)..].IndexOf("*/");
                if (end < 0) break;
                i += end + 3;
            }
            else if (c == 't' && (i == 0 || !(char.IsLetterOrDigit(input[i - 1]) || input[i - 1] is '_' or '$' or '.')))
            {
                if (Invokes(input[i..], "tools.collaboration__subscribe")) subscribe++;
                if (Invokes(input[i..], "tools.collaboration__unsubscribe")) unsubscribe++;
            }
        }
        return subscribe + unsubscribe > 0 ? new Call(subscribe, unsubscribe) : null;
    }

    private static bool Invokes(ReadOnlySpan<char> input, string name) =>
        input.StartsWith(name, StringComparison.Ordinal) && input[name.Length..].TrimStart().StartsWith("(");

    private void Record(Call call, JsonElement row, string? text)
    {
        if (text is null || !text.AsSpan().TrimStart().StartsWith("{")) return;
        try
        {
            using var document = JsonDocument.Parse(text);
            var state = document.RootElement;
            // Match the complete SubscriptionState. Ignore previews, nested objects,
            // errors and unrelated text from other tools in the same cell.
            if (state.GetPropertyCount() != 5 || !state.TryGetProperty("last_message_id", out var last)
                || (last.ValueKind != JsonValueKind.Null && (last.ValueKind != JsonValueKind.String || !last.TryGetGuid(out _)))
                || !state.TryGetProperty("thread_id", out _) || !ReadThread(state, out var thread)
                || Text(state, "channel_name") is not string channel || string.IsNullOrWhiteSpace(channel)
                || Text(state, "target_agent") is not string target || !AbsoluteAgent(target)
                || Field(state, "enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return;
            bool enabled = Field(state, "enabled").GetBoolean();
            if (enabled ? call.Subscribed >= call.Subscribe : call.Unsubscribed >= call.Unsubscribe)
            {
                incomplete = true;
                return;
            }
            if (call.Target is not null && (target != call.Target || call.Thread != thread
                || (call.Channel is not null && call.Channel != channel))) return;
            if (Field(row, "timestamp") is not { ValueKind: JsonValueKind.String } stamp
                || !stamp.TryGetDateTimeOffset(out var timestamp) || Changes.Count >= 40_000)
            {
                incomplete = true;
                return;
            }
            long at = timestamp.ToUnixTimeMilliseconds();
            if (at > through) return;
            if (enabled) call.Subscribed++;
            else call.Unsubscribed++;
            Changes.Add((JsonNode)new JsonObject
            {
                ["at"] = at, ["channel"] = channel, ["threadId"] = thread?.ToString(),
                ["target"] = target, ["enabled"] = enabled,
            });
        }
        catch (JsonException) { } // Code-mode outputs may be arbitrary plain text.
    }

    private static bool ReadThread(JsonElement value, out Guid? thread)
    {
        thread = null;
        if (!Present(value, "thread_id")) return true;
        if (Field(value, "thread_id") is not { ValueKind: JsonValueKind.String } id || !id.TryGetGuid(out var guid))
            return false;
        thread = guid;
        return true;
    }

    private static bool AbsoluteAgent(string path) => path is "/root" or "/morpheus"
        || (path.StartsWith("/root/", StringComparison.Ordinal)
            && path[6..].Split('/').All(part => part is not ("" or "root")
                && part.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')));
}
