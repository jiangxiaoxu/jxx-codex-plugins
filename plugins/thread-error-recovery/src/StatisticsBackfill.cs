using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using static ThreadErrorRecovery.LocalStore;

namespace ThreadErrorRecovery;

internal sealed partial class Statistics
{
    internal Task Work { get; private set; } = Task.CompletedTask;

    // A scan may outlive a panel view. Share progress across stdio hosts and
    // exclude resets without holding a SQLite transaction during file I/O.
    private FileStream? TryLock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { return File.Open(Path.ChangeExtension(path, ".backfill.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException e) when ((e.HResult & 0xffff) == 32) { return null; }
    }

    internal void Populate(JsonObject state, string action)
    {
        if (action == "backfill")
        {
            var gate = TryLock();
            if (gate != null)
            {
                try
                {
                    using var db = Open();
                    using var tx = db.BeginTransaction();
                    Execute(tx, "INSERT OR REPLACE INTO backfill(id) VALUES(1)");
                    tx.Commit();
                    Work = Task.Run(() => Import(gate));
                }
                catch { gate.Dispose(); throw; }
            }
        }
        using var reset = action == "resetStats" ? TryLock() : null;
        if (action == "resetStats" && reset == null)
            throw new InvalidOperationException("History backfill is running. Reset statistics after it finishes.");
        state["statistics"] = Snapshot(state, reset != null);
    }

    private void Import(FileStream gate)
    {
        using (gate)
        {
            try
            {
                var turns = History.Read(home, out int skipped);
                using var db = Open();
                using var tx = db.BeginTransaction();
                int added = 0;
                foreach (var item in turns)
                {
                    if (item.Identity["kind"]?.GetValue<string>() == "unknown" && AlreadyImported(tx, item)) continue;
                    bool moved = item.Alias != null && ReconcileAlias(tx, item);
                    if (AddTurn(tx, item.Thread, item.Turn, item.At) && !moved) added++;
                    if (item.Identity["kind"]?.GetValue<string>() is "main" or "subagent")
                        Label(tx, item.Thread, item.Identity, history: true);
                }
                Execute(tx, """
                    UPDATE backfill SET finished=$now, added=$added, duplicates=$duplicates, skipped=$skipped
                    """, ("$now", Now), ("$added", added), ("$duplicates", turns.Count - added), ("$skipped", skipped));
                tx.Commit();
            }
            catch (Exception error)
            {
                try
                {
                    using var db = Open();
                    using var tx = db.BeginTransaction();
                    Execute(tx, "UPDATE backfill SET finished=$now,error=$error",
                        ("$now", Now), ("$error", $"No changes were saved ({error.GetType().Name})."));
                    tx.Commit();
                }
                catch (Exception saveError) { Console.Error.WriteLine(saveError.Message); }
            }
        }
    }

    // A prior scan may have seen the rollout, while only its orphaned index
    // entry remains today. A turn ID alone is insufficient for matching.
    private static bool AlreadyImported(SqliteTransaction tx, HistoricalTurn item)
    {
        using var match = Command(tx, """
            SELECT count(*) FROM turns WHERE turn=$turn AND at BETWEEN $start AND $end
            """, ("$turn", item.Turn), ("$start", item.At), ("$end", item.At + 999));
        return (long)match.ExecuteScalar()! == 1;
    }

    // An archived session may have been renumbered. Remember the old key even
    // if only the index is readable on the next scan. Move any earlier count.
    private static bool ReconcileAlias(SqliteTransaction tx, HistoricalTurn item)
    {
        Execute(tx, "INSERT OR REPLACE INTO turn_aliases VALUES($alias,$turn,$thread)",
            ("$alias", item.Alias), ("$turn", item.Turn), ("$thread", item.Thread));
        if (Execute(tx, "DELETE FROM turns WHERE thread=$alias AND turn=$turn",
            ("$alias", item.Alias), ("$turn", item.Turn)) == 0) return false;
        Execute(tx, """
            DELETE FROM threads WHERE id=$alias AND count=1;
            UPDATE threads SET count=count-1, last_at=(SELECT max(at) FROM turns WHERE thread=$alias)
                WHERE id=$alias;
            """, ("$alias", item.Alias));
        return true;
    }

    private void ReadResult(SqliteTransaction tx, JsonObject state)
    {
        using var cmd = Command(tx, "SELECT finished,added,duplicates,skipped,error FROM backfill");
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return;
        if (reader.IsDBNull(0))
        {
            using var probe = TryLock();
            state["backfill"] = probe == null
                ? new JsonObject { ["status"] = "running" }
                : new JsonObject { ["status"] = "error", ["error"] = "Backfill was interrupted. Run it again to retry." };
            return;
        }
        state["backfill"] = reader.IsDBNull(4)
            ? new JsonObject
            {
                ["status"] = "completed", ["finishedAt"] = reader.GetInt64(0),
                ["added"] = reader.GetInt32(1), ["duplicates"] = reader.GetInt32(2), ["skipped"] = reader.GetInt32(3),
            }
            : new JsonObject { ["status"] = "error", ["error"] = reader.GetString(4) };
    }
}
