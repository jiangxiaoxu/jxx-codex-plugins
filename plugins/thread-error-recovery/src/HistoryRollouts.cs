using System.Buffers;
using System.Text.Json;
using ZstdSharp;

namespace ThreadErrorRecovery;

internal static class HistoryRollouts
{
    internal static int Read(string home, Action<string, string, long, bool> turn, Action<string, JsonElement> meta)
    {
        int skipped = 0;
        var buffer = new byte[128 * 1024];
        var partial = new ArrayBufferWriter<byte>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        foreach (string folder in new[] { "sessions", "archived_sessions" })
        {
            string directory = Path.Combine(home, folder);
            if (!Directory.Exists(directory)) continue;
            try
            {
                foreach (string file in Directory.EnumerateFiles(directory, "rollout-*.jsonl*", options))
                {
                    bool compressed = file.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase);
                    if (!compressed && !file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        using var source = new FileStream(file, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                        using var decoded = compressed ? new DecompressionStream(source, leaveOpen: true) : null;
                        if (!Scan((Stream?)decoded ?? source, buffer, partial, turn, meta)) skipped++;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException
                        or InvalidDataException or ZstdException)
                    {
                        skipped++;
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }
        return skipped;
    }

    private static bool Scan(Stream source, byte[] buffer, ArrayBufferWriter<byte> partial,
        Action<string, string, long, bool> turn, Action<string, JsonElement> meta)
    {
        string? thread = null;
        long start = 0;
        bool overflow = false;
        partial.ResetWrittenCount();
        // Parse complete lines in place. Bound split lines like Thread Memory's rollout reader.
        int count;
        while ((count = source.Read(buffer)) > 0)
        {
            ReadOnlyMemory<byte> block = buffer.AsMemory(0, count);
            while (!block.IsEmpty)
            {
                int newline = block.Span.IndexOf((byte)'\n');
                var line = newline < 0 ? block : block[..newline];
                if (partial.WrittenCount + line.Length > 32 * 1024 * 1024) overflow = true;
                if (!overflow && (newline < 0 || partial.WrittenCount > 0))
                {
                    partial.Write(line.Span);
                    line = partial.WrittenMemory;
                }
                if (newline < 0) break;
                if (!overflow) Visit(line);
                partial.ResetWrittenCount();
                overflow = false;
                block = block[(newline + 1)..];
            }
        }
        if (!overflow && partial.WrittenCount > 0) Visit(partial.WrittenMemory);
        return thread != null;

        void Visit(ReadOnlyMemory<byte> line)
        {
            if (thread == null)
            {
                if (line.Span.IndexOf("\"session_meta\""u8) < 0) return;
                if (line.Span.StartsWith("\uFEFF"u8)) line = line[3..];
            }
            else if (line.Span.IndexOf("\"cyber_policy\""u8) < 0 && line.Span.IndexOf("\"cyberPolicy\""u8) < 0) return;

            try
            {
                using var document = JsonDocument.Parse(line);
                var row = document.RootElement;
                var payload = Property(row, "payload");
                if (thread == null)
                {
                    if (Text(row, "type") != "session_meta" || Text(payload, "id") is not string id ||
                        !Guid.TryParseExact(id, "D", out _)) return;
                    thread = id;
                    var boundary = Property(payload, "subagent_history_start_ordinal");
                    if (boundary.ValueKind == JsonValueKind.Number) boundary.TryGetInt64(out start);
                    meta(id, payload);
                    return;
                }
                if (Text(row, "type") != "event_msg" || Text(payload, "type") != "task_complete" ||
                    Text(payload, "status") is not (null or "failed") ||
                    Text(payload, "turn_id") is not { Length: > 0 } turnId ||
                    Text(Property(payload, "error"), "codex_error_info") is not ("cyber_policy" or "cyberPolicy"))
                    return;
                var timestamp = Property(row, "timestamp");
                var completed = Property(payload, "completed_at");
                long? time = timestamp.ValueKind == JsonValueKind.String && timestamp.TryGetDateTimeOffset(out var date)
                    ? date.ToUnixTimeMilliseconds() : null;
                // The history index uses completion seconds. A delayed log write can cross a second boundary.
                if (completed.ValueKind == JsonValueKind.Number && completed.TryGetInt64(out long seconds)
                    && seconds is >= 0 and <= 253402300799 && time / 1000 != seconds)
                    time = seconds * 1000;
                var ordinal = Property(row, "ordinal");
                bool inherited = start > 0 && ordinal.ValueKind == JsonValueKind.Number &&
                    ordinal.TryGetInt64(out long index) && index < start;
                if (time > 0) turn(thread, turnId, time.Value, inherited);
            }
            catch (JsonException) { /* Ignore a malformed or partially written record. */ }
        }
    }

    private static JsonElement Property(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement obj, string name) =>
        Property(obj, name) is { ValueKind: JsonValueKind.String } value ? value.GetString()?.Trim() : null;
}
