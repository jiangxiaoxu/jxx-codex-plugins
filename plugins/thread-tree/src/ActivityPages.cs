using System.Text.Json;
using ZstdSharp;
using static ThreadTree.Notifications;

namespace ThreadTree;

internal sealed class ActivityPages(string home, string rootId, string agentId, string recipient, Action<JsonElement> observe)
{
    private sealed record Prefix(string Id, long EndOrdinal, long EndOffset);
    private readonly HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string?>? files;
    private bool partial;

    internal static bool Read(string home, string path, string rootId, string agentId, string recipient,
        Action<JsonElement> observe)
    {
        var pages = new ActivityPages(home, rootId, agentId, recipient, observe);
        pages.visited.Add(Path.GetFullPath(path));
        using var current = Open(path);
        pages.Scan(current, pages.PageId(path), null, emit: true);
        return pages.partial;
    }

    private void ReadOlder(Prefix? prefix)
    {
        if (prefix is null) return;
        try
        {
            files ??= FindPages();
            if (visited.Count >= 64 || files.GetValueOrDefault(prefix.Id) is not string path || !visited.Add(path))
                throw new InvalidDataException();

            // Verify the entire prefix before passing even one event to the observer. Replay
            // the same immutable file handle so a rename cannot swap in an unchecked page.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Prefix? ScanPage(bool emit)
            {
                file.Position = 0;
                using var decompressed = path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
                    ? new DecompressionStream(file, leaveOpen: true) : null;
                return Scan((Stream?)decompressed ?? file, prefix.Id, prefix, emit);
            }
            var previous = ScanPage(emit: false);
            ReadOlder(previous);
            ScanPage(emit: true);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ZstdException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            partial = true;
        }
    }

    private Prefix? Scan(Stream stream, string? pageId, Prefix? limit, bool emit)
    {
        using var lines = Lines(stream, limit?.EndOffset).GetEnumerator();
        if (!lines.MoveNext()) throw new InvalidDataException();
        var first = lines.Current;
        long offset = first.Length;
        long? ordinal;
        Prefix? previous;
        using (var header = JsonDocument.Parse(first.Span.StartsWith("\uFEFF"u8) ? first[3..] : first,
            new JsonDocumentOptions { MaxDepth = 1000 }))
        {
            var meta = Header(header.RootElement, rootId, agentId, recipient);
            ordinal = Number(header.RootElement, "ordinal");
            if (limit is not null && (ordinal is null or < 0 || ordinal >= limit.EndOrdinal || first.Span[^1] != '\n'))
                throw new InvalidDataException();
            previous = Previous(meta, ordinal, pageId);
            if (limit is null) ReadOlder(previous);
            if (emit) observe(header.RootElement);
        }

        while (lines.MoveNext())
        {
            var raw = lines.Current;
            try
            {
                using var document = JsonDocument.Parse(raw);
                var row = document.RootElement;
                if (Text(row, "type") == "session_meta")
                {
                    // A concatenated file no longer establishes ownership of the remaining records.
                    if (limit is not null) throw new InvalidDataException();
                    partial = true;
                    break;
                }
                if (limit is not null)
                {
                    offset += raw.Length;
                    ordinal++;
                    if (raw.Span[^1] != '\n' || Number(row, "ordinal") != ordinal || ordinal >= limit.EndOrdinal)
                        throw new InvalidDataException();
                }
                if (emit) observe(row);
            }
            catch (Exception error) when (emit && error is JsonException or InvalidOperationException or FormatException)
            {
                partial = true;
            }
        }
        if (limit is not null && (offset != limit.EndOffset || ordinal != limit.EndOrdinal - 1))
            throw new InvalidDataException();
        return previous;
    }

    private Prefix? Previous(JsonElement meta, long? ordinal, string? pageId)
    {
        if (!Present(meta, "history_base")) return null;
        var link = Field(meta, "history_base");
        if (!Guid.TryParseExact(Text(link, "thread_id"), "D", out var id)
            || Number(link, "end_ordinal_exclusive") is not long end || end < 1 || end != ordinal
            || Number(link, "end_byte_offset") is not long offset || offset < 1)
        {
            partial = true;
            return null;
        }
        if (Guid.TryParseExact(Text(meta, "forked_from_id"), "D", out var parent) && parent.ToString() != agentId)
        {
            // Older forks lack a logical cutoff. Their original file always points into
            // inherited history, even if the parent already used a reverted rollout ID.
            if (end <= Number(meta, "forked_from_ordinal_exclusive")
                || (!Present(meta, "forked_from_ordinal_exclusive") && (id == parent || pageId == agentId)))
                return null;
        }
        return new Prefix(id.ToString(), end, offset);
    }

    private static long? Number(JsonElement row, string key) =>
        Field(row, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out long number) ? number : null;

    private string? PageId(string path)
    {
        string name = Path.GetFileName(path);
        if (name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (!name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase)
            || !name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return null;
        var stem = Path.GetFileNameWithoutExtension(name);
        const string timestamp = "yyyy-MM-ddTHH-mm-ss";
        int ownerStart = "rollout-".Length + timestamp.Length + 1;
        if (stem.Length < ownerStart || stem[ownerStart - 1] != '-'
            || !DateTime.TryParseExact(stem.AsSpan("rollout-".Length, timestamp.Length), timestamp,
                null, System.Globalization.DateTimeStyles.None, out _)) return null;
        var ids = stem[ownerStart..].Split('_', 2);
        return ids[0].Equals(agentId, StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(ids[^1], "D", out var id) ? id.ToString() : null;
    }

    // history_base.thread_id denotes a rollout ID. Original files use the owner's ID,
    // later files use owner_rollout. Only enumerate this owner's names, once per chain.
    private Dictionary<string, string?> FindPages()
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in new[] { "sessions", "archived_sessions" })
        {
            string directory = Path.Combine(home, folder);
            if (!Directory.Exists(directory)) continue;
            foreach (string path in Directory.EnumerateFiles(directory, $"rollout-*-{agentId}*.jsonl*", SearchOption.AllDirectories))
            {
                if (PageId(path) is not string key) continue;
                if (!result.TryAdd(key, Path.GetFullPath(path))) result[key] = null;
            }
        }
        return result;
    }
}
