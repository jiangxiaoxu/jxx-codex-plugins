using System.Text.Json;
using System.Text.Json.Nodes;
using ThreadMemoryHook;

namespace ThreadMemoryCli;

internal sealed record HistorySegment(
    string Path, string Id, JsonElement Header, long? EndOffset = null, long? EndOrdinal = null);

internal sealed record WindowSelector(string Value, int? Number = null, Guid? Id = null)
{
    // Callers keep the last matching boundary, including when numbers repeat.
    internal bool MatchesClosed(int number, Guid? id) =>
        Value == "previous" || Number == number || (Id.HasValue && Id == id);

    internal bool MatchesOpen(WindowIds ids) => Value == "current" || (Id is Guid id && ids.IsCurrent(id));
}

// A compacted record ends one window and names the next one.
internal sealed class WindowIds(IReadOnlyList<HistorySegment> segments)
{
    // A fresh fork can use its source's ID until a cold resume reads the fork's
    // own header. Both identify the same interval until the first compaction.
    private bool hasBoundary;
    internal Guid? Current { get; private set; } = segments.Select(HeaderId).LastOrDefault(id => id.HasValue);

    internal bool IsCurrent(Guid id) => Current == id || (!hasBoundary &&
        segments.Any(segment => HeaderId(segment) == id));

    internal Guid? Close(HistorySegment segment, JsonElement payload)
    {
        // Later fork headers cannot identify a boundary in an ancestor's rollout.
        Guid? prior = hasBoundary ? Current : HeaderId(segment);
        hasBoundary = true;
        Current = Read(payload, "window_id");
        // A synthetic inherited window 0 can open the very ID already in the header.
        return Read(payload, "previous_window_id") ?? (prior != Current ? prior : null);
    }

    private static Guid? HeaderId(HistorySegment segment) => Read(segment.Header.Get("context_window"), "window_id");

    internal static Guid? Read(JsonElement value, string field) =>
        Guid.TryParseExact(value.Text(field), "D", out var id) ? id : null;
}

internal readonly record struct HistoryCopySource(string? ForkParent, string? SpawnParent)
{
    internal void AddTo(JsonObject result)
    {
        result["timestamp_origin"] = "copied_at";
        if (ForkParent is { Length: > 0 })
            result["forked_from_thread_id"] = ForkParent;
        else if (SpawnParent is { Length: > 0 })
            result["copied_from_thread_id"] = SpawnParent;
    }
}

internal sealed record HistoryRow(
    HistorySegment Segment, long Line, long Offset, JsonElement Value, string Digest, int Window,
    string? Turn, string? Cwd, string Origin, string? OwnerThreadId, long NextOffset = 0,
    bool Gap = false, bool Copied = false, bool OwnershipUnknown = false)
{
    internal JsonElement Payload => Value.Get("payload");
    internal string Type => Value.Text("type") ?? "";
    internal string? ItemType => Payload.Text("type");
    internal string? Timestamp => Value.Text("timestamp");
    internal string Path => Segment.Path;
    internal HistoryCopySource? CopySource => Copied
        ? new(Segment.Header.Text("forked_from_id"), SessionFiles.SpawnParent(Segment.Header)) : null;
    internal string Cursor => FormattableString.Invariant($"{Segment.Id}:{Line}");

    internal string Ref(string kind = "record", int? index = null, int? start = null, int? end = null) =>
        HistoryRef.FromRow(this, kind, index, start, end).ToString();
}

internal static class HistoryJson
{
    internal static JsonElement Get(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    internal static string? Text(this JsonElement element, string name) => element.Get(name).StringValue();

    internal static string? StringValue(this JsonElement element) => HistoryWire.String(element);

    internal static IEnumerable<JsonElement> Items(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : Enumerable.Empty<JsonElement>();

    internal static IEnumerable<JsonProperty> Properties(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Object ? element.EnumerateObject() : Enumerable.Empty<JsonProperty>();

    internal static JsonNode? ToNode(this JsonElement element) =>
        element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : JsonNode.Parse(HistoryWire.RenderRaw(element));
}

internal sealed class CliInputException(string message, string code = "invalid_input") : Exception(message)
{
    internal string Code { get; } = code;
}

internal sealed class RolloutReadException(string message, string path, long line) : Exception(message)
{
    internal string Path { get; } = path;
    internal long Line { get; } = line;
}
