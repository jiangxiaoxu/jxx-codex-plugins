using System.Text.Json;
using System.Text.Json.Nodes;
using static ThreadTree.Notifications;

namespace ThreadTree;

internal sealed partial class ActivityChanges(string recipient, long through)
{
    // Keep the pairing across history pages, but never retain the script or output body.
    private sealed class Call(string name = "exec")
    {
        internal readonly string Name = name;
        internal bool Direct => Name != "exec";
        internal long? RequestedAt;
        internal int Subscribe, Unsubscribe, Subscribed, Unsubscribed;
        internal string? Target, Channel;
        internal Guid? Thread;
        internal Dictionary<ReadTarget, int>? Reads;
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
        if (call.Reads is { Count: > 0 }) incomplete = true;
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
            long? start = Timestamp(row);
            if (start > through || Request(payload, type) is not { } call) return;
            call.RequestedAt = start;
            if (string.IsNullOrWhiteSpace(id)) CheckResult(call);
            else pending[id] = call;
            return;
        }
        if (type is not ("custom_tool_call_output" or "function_call_output")
            || id is null || !pending.TryGetValue(id, out var request)
            || (type == "function_call_output") != request.Direct) return;
        pending.Remove(id);
        if (Timestamp(row) is not long at || at > through
            || (Present(payload, "name") && Text(payload, "name") != request.Name)
            || (request.Direct && Present(payload, "namespace") && Text(payload, "namespace") != "collaboration"))
        {
            CheckResult(request);
            return;
        }
        if (request.Reads is not null && at < request.RequestedAt)
        {
            incomplete = true;
            request.Reads = null;
        }
        var output = Field(payload, "output");
        if (output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
                if (Text(item, "type") == "input_text")
                    Record(request, at, Text(item, "text"));
        }
        else if (output.ValueKind == JsonValueKind.String)
            Record(request, at, output.GetString());
        // A yielded, truncated or unprinted result cannot establish the remaining operations.
        CheckResult(request);
    }

    private static long? Timestamp(JsonElement row) =>
        Field(row, "timestamp") is { ValueKind: JsonValueKind.String } stamp
            && stamp.TryGetDateTimeOffset(out var timestamp) ? timestamp.ToUnixTimeMilliseconds() : null;

    private Call? Request(JsonElement payload, string type)
    {
        var name = Text(payload, "name");
        if (type == "custom_tool_call")
        {
            // Code mode can run several tools in a cell. Its input identifies candidate
            // operations only. All event fields must come from a separate result object.
            if (name != "exec" || Text(payload, "namespace") is not (null or "functions")
                || Text(payload, "input") is not string input) return null;
            return CodeOperations(input);
        }
        if (Text(payload, "namespace") != "collaboration"
            || name is not ("subscribe" or "unsubscribe" or "read_post" or "read_thread")
            || Text(payload, "arguments") is not string arguments) return null;
        using var document = JsonDocument.Parse(arguments);
        if (name is "read_post" or "read_thread")
        {
            var call = new Call(name);
            ExpectRead(call, name == "read_thread", arguments.AsSpan().Trim());
            return call.Reads is null ? null : call;
        }
        var args = document.RootElement;
        string? channel = Text(args, "channel_name");
        if (!ReadThread(args, out var thread) || (channel is null) == (thread is null)) return null;
        string target = Text(args, "target_agent") ?? recipient;
        if (!target.StartsWith('/')) target = recipient + "/" + target;
        return new Call(name)
        {
            Target = target, Channel = channel, Thread = thread,
            Subscribe = name == "subscribe" ? 1 : 0, Unsubscribe = name == "unsubscribe" ? 1 : 0,
        };
    }

    private Call? CodeOperations(ReadOnlySpan<char> input)
    {
        if (!input.Contains("tools.collaboration__", StringComparison.Ordinal)) return null;
        var call = new Call();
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
                var code = input[i..];
                if (Invokes(code, "tools.collaboration__subscribe")) call.Subscribe++;
                else if (Invokes(code, "tools.collaboration__unsubscribe")) call.Unsubscribe++;
                else if (Invokes(code, "tools.collaboration__read_post")) ExpectCodeRead(call, false, code);
                else if (Invokes(code, "tools.collaboration__read_thread")) ExpectCodeRead(call, true, code);
            }
        }
        return call.Subscribe + call.Unsubscribe > 0 || call.Reads is not null ? call : null;
    }

    private static bool Invokes(ReadOnlySpan<char> input, string name) =>
        input.StartsWith(name, StringComparison.Ordinal) && input[name.Length..].TrimStart().StartsWith("(");

    private void Record(Call call, long at, string? text)
    {
        if (text is null || !text.AsSpan().TrimStart().StartsWith("{")) return;
        try
        {
            using var document = JsonDocument.Parse(text);
            var state = document.RootElement;
            if (call.Reads is { Count: > 0 } reads && !state.TryGetProperty("enabled", out _))
            {
                RecordRead(reads, at, state);
                return;
            }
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
            if (Changes.Count >= 40_000)
            {
                incomplete = true;
                return;
            }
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
