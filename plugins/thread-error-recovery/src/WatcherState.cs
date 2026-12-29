using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ThreadErrorRecovery;

internal sealed partial class Watcher
{
    private const int FailureMs = 15_000, CompactionMs = 180_000, RememberMs = 300_000;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static bool IsThread(string? id) => id?.Length == 36 && Guid.TryParseExact(id, "D", out _);
    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var result) ? result : null;
    private static bool? Flag(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var result) ? result : null;
    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var result) ? result : null;

    // Keep the previous on-disk format. Deadlines use absolute milliseconds,
    // while Since is compared with the app-server's completedAt in seconds.
    private sealed record Check(long Due, long Deadline, long Since, string? Failure = null,
        string? Candidate = null, bool RecheckedActive = false, long? NewSignalSince = null)
    {
        internal Check Retry(int delay) => this with { Due = Math.Min(Now + delay, Deadline) };

        internal static Check? Parse(JsonObject item, long now)
        {
            if (item.Any(p => p.Key is not ("due" or "deadline" or "since" or "failure" or
                "candidate" or "rechecked_active" or "new_signal_since")))
                return null;
            string? failure = Text(item["failure"]), candidate = Text(item["candidate"]);
            long? signal = Number(item["new_signal_since"]);
            bool? active = item.ContainsKey("rechecked_active") ? Flag(item["rechecked_active"]) : false;
            int window = failure is null ? FailureMs : CompactionMs;
            if (Number(item["deadline"]) is not long end || end <= now || end > now + window ||
                Number(item["due"]) is not long due || due < end - window || due > end ||
                Number(item["since"]) is not long since || since <= 0 || since > now / 1000 ||
                active is null ||
                item["failure"] is not null && string.IsNullOrEmpty(failure) ||
                item["candidate"] is not null && (string.IsNullOrEmpty(candidate) || candidate == failure) ||
                item["new_signal_since"] is not null && (signal is null or <= 0 || signal > now / 1000) ||
                active.Value && candidate is null || failure is null && (candidate is not null || signal is not null))
                return null;
            return new Check(due, end, since, failure, candidate, active.Value, signal);
        }

        internal JsonObject ToJson() => new()
        {
            ["due"] = Due, ["deadline"] = Deadline, ["since"] = Since, ["failure"] = Failure,
            ["candidate"] = Candidate, ["rechecked_active"] = RecheckedActive, ["new_signal_since"] = NewSignalSince,
        };
    }

    private readonly Dictionary<string, Check> pending = new();
    private readonly HashSet<(string Thread, string Turn)> handled = new();
    private readonly List<(string Thread, string Turn, long Expires)> recent = new();
    private readonly string path;

    private static string StatePath(string home)
    {
        using var process = Process.GetCurrentProcess();
        return Path.Combine(home, "state", "plugins", "thread-error-recovery", $"watcher-{process.SessionId}.json");
    }

    private void Load()
    {
        if (!File.Exists(path))
            return;
        pending.Clear();
        handled.Clear();
        recent.Clear();
        try
        {
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject data ||
                data["recent"] is not JsonArray attempts || data["pending"] is not JsonObject checks)
                throw new JsonException();
            long now = Now;
            foreach (var item in attempts.OfType<JsonObject>())
            {
                if (item.Count == 3 && Text(item["thread"]) is string thread && IsThread(thread) &&
                    Text(item["turn"]) is { Length: > 0 } turn &&
                    Number(item["expires"]) is long expires && expires > now && expires <= now + RememberMs)
                {
                    recent.Add((thread, turn, expires));
                    handled.Add((thread, turn));
                }
            }
            foreach (var (thread, node) in checks)
            {
                if (IsThread(thread) && node is JsonObject item && Check.Parse(item, now) is Check check &&
                    (check.Failure is null || handled.Contains((thread, check.Failure))))
                    pending.Add(thread, check);
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        {
            pending.Clear();
            recent.Clear();
            handled.Clear();
            report("error", "", "The saved watcher state was invalid and has been reset.");
        }
        Save();
    }

    private void Remember(string thread, string turn)
    {
        handled.Add((thread, turn));
        recent.Add((thread, turn, Now + RememberMs));
    }

    private void Save()
    {
        var checks = new JsonObject();
        foreach (var (thread, check) in pending)
            checks[thread] = check.ToJson();
        var attempts = new JsonArray();
        foreach (var (thread, turn, expires) in recent)
            attempts.Add((JsonNode)new JsonObject { ["thread"] = thread, ["turn"] = turn, ["expires"] = expires });

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = Path.ChangeExtension(path, ".tmp");
        using (var stream = File.Create(temporary))
        {
            using (var writer = new Utf8JsonWriter(stream))
                new JsonObject { ["pending"] = checks, ["recent"] = attempts }.WriteTo(writer);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}
