using System.Text.Json;
using System.Text.Json.Nodes;

namespace ThreadMemoryCli;

internal sealed record HistorySegment(
    string Path, string Id, JsonElement Header, long? EndOffset = null, long? EndOrdinal = null);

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
