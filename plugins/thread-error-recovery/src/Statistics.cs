using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ThreadErrorRecovery;

// Both the panel host (including while stopped) and listener may update this
// file. Serialize the short read/modify/replace operation across processes.
internal sealed class Statistics(string home)
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static readonly int Session = Process.GetCurrentProcess().SessionId;
    private readonly string path = Path.Combine(home, "state", "plugins", "thread-error-recovery", $"statistics-{Session}.json");

    private JsonObject Access(Func<JsonObject, bool> change)
    {
        using var mutex = new Mutex(false, @"Local\ThreadErrorRecoveryStats-" +
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant()))));
        try { if (!mutex.WaitOne(1500)) throw new TimeoutException(); }
        catch (AbandonedMutexException) { }
        try
        {
            bool exists = File.Exists(path);
            var data = exists ? JsonNode.Parse(File.ReadAllBytes(path))!.AsObject() :
                new JsonObject { ["since"] = Now, ["threads"] = new JsonObject(), ["ignored"] = new JsonObject() };
            if (change(data) || !exists)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = path + ".tmp";
                using (var stream = File.Create(temp))
                using (var writer = new Utf8JsonWriter(stream))
                    data.WriteTo(writer);
                File.Move(temp, path, true);
            }
            return data;
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal void Record(string thread, string? turn, JsonObject? identity, long? completedAt, long? observedAt)
    {
        Access(data =>
        {
            var threads = data["threads"]!.AsObject();
            var ignored = data["ignored"]!.AsObject();
            long now = Now;
            long since = data["since"]!.GetValue<long>();
            if (data["reset"] != null && (observedAt < since || completedAt < since / 1000)) return false;
            if (turn != null && ignored[thread + "/" + turn]?.GetValue<long>() > now) return false;
            if (threads[thread] is not JsonObject row)
            {
                if (turn == null) return false;
                threads[thread] = row = new JsonObject
                {
                    ["threadId"] = thread, ["rootId"] = thread, ["kind"] = "unknown",
                    ["name"] = "", ["chatName"] = "", ["turns"] = new JsonObject(),
                };
            }
            var turns = row["turns"]!.AsObject();
            bool added = turn != null && !turns.ContainsKey(turn);
            if (added)
            {
                turns[turn!] = now;
                row["lastAt"] = now;
            }
            bool changed = false;
            if (identity != null)
                foreach (var (key, value) in identity)
                    if (value?.GetValue<string>() is { Length: > 0 } label && row[key]?.GetValue<string>() != label)
                    {
                        row[key] = label;
                        changed = true;
                    }
            return added || changed;
        });
    }

    internal JsonObject Snapshot(bool reset)
    {
        try
        {
            var data = Access(state =>
            {
                if (!reset) return false;
                long now = Now;
                var threads = state["threads"]!.AsObject();
                var ignored = state["ignored"]!.AsObject();
                // Keep only short-lived duplicate protection for in-flight checks.
                foreach (var key in ignored.Where(p => p.Value!.GetValue<long>() <= now).Select(p => p.Key).ToArray())
                    ignored.Remove(key);
                foreach (var (thread, row) in threads)
                    foreach (var (id, at) in row!["turns"]!.AsObject())
                        if (at!.GetValue<long>() + 300_000 > now)
                            ignored[thread + "/" + id] = at.GetValue<long>() + 300_000;
                threads.Clear();
                state["since"] = now;
                state["reset"] = true;
                return true;
            });
            var rows = new JsonArray();
            var result = new JsonObject
            {
                ["since"] = data["since"]!.GetValue<long>(), ["rows"] = rows,
                ["total"] = 0, ["main"] = 0, ["subagent"] = 0, ["unknown"] = 0,
            };
            var records = data["threads"]!.AsObject();
            var names = new Dictionary<string, string>();
            foreach (var row in records.Select(p => p.Value!.AsObject()).OrderByDescending(r => r["lastAt"]!.GetValue<long>()))
            {
                string kind = row["kind"]!.GetValue<string>();
                int count = row["turns"]!.AsObject().Count;
                row.Remove("turns");
                row["count"] = count;
                string root = row["rootId"]!.GetValue<string>();
                if (row["chatName"]!.GetValue<string>() is { Length: > 0 } name) names.TryAdd(root, name);
                result[kind] = result[kind]!.GetValue<int>() + count;
                result["total"] = result["total"]!.GetValue<int>() + count;
                rows.Add(row.DeepClone());
            }
            foreach (var row in rows)
                if (names.TryGetValue(row!["rootId"]!.GetValue<string>(), out var name)) row["chatName"] = name;
            return result;
        }
        catch (Exception error)
        {
            return new JsonObject { ["error"] = $"Statistics unavailable ({error.GetType().Name})." };
        }
    }
}
