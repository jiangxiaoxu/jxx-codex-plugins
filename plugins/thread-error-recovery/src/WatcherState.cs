using Microsoft.Data.Sqlite;
using static ThreadErrorRecovery.LocalStore;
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

    // Deadlines use milliseconds. Since compares with completedAt in seconds.
    private sealed record Check(long Due, long Deadline, long Since, string? Failure = null,
        string? Candidate = null, bool RecheckedActive = false, long? NewSignalSince = null)
    {
        internal Check Retry(int delay) => this with { Due = Math.Min(Now + delay, Deadline) };

        internal bool Valid(long now)
        {
            int window = Failure is null ? FailureMs : CompactionMs;
            return Deadline > now && Deadline <= now + window && Due >= Deadline - window && Due <= Deadline &&
                Since > 0 && Since <= now / 1000 && Failure != "" &&
                (Candidate is null || Candidate.Length > 0 && Candidate != Failure) &&
                (NewSignalSince is null || NewSignalSince > 0 && NewSignalSince <= now / 1000) &&
                (!RecheckedActive || Candidate != null) &&
                (Failure != null || Candidate == null && NewSignalSince == null);
        }
    }

    private readonly Dictionary<string, Check> pending = new();
    private readonly HashSet<(string Thread, string Turn)> handled = new();
    private readonly List<(string Thread, string Turn, long Expires)> recent = new();
    private readonly string path;

    private SqliteConnection OpenState()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 2 }.ToString());
        try
        {
            db.Open();
            using var sync = db.CreateCommand();
            sync.CommandText = "PRAGMA synchronous=FULL";
            sync.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private void Load()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var db = OpenState();
        using var tx = db.BeginTransaction();
        Execute(tx, """
            CREATE TABLE IF NOT EXISTS recent(
                thread TEXT NOT NULL, turn TEXT NOT NULL, expires INTEGER NOT NULL, PRIMARY KEY(thread,turn)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS pending(
                thread TEXT PRIMARY KEY, due INTEGER NOT NULL, deadline INTEGER NOT NULL, since INTEGER NOT NULL,
                failure TEXT, candidate TEXT, rechecked_active INTEGER NOT NULL CHECK(rechecked_active IN (0,1)),
                new_signal_since INTEGER
            );
            """);
        pending.Clear();
        handled.Clear();
        recent.Clear();
        long now = Now;
        using (var select = Command(tx, "SELECT thread,turn,expires FROM recent"))
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                string thread = reader.GetString(0), turn = reader.GetString(1);
                long expires = reader.GetInt64(2);
                if (IsThread(thread) && turn.Length > 0 && expires > now && expires <= now + RememberMs)
                {
                    recent.Add((thread, turn, expires));
                    handled.Add((thread, turn));
                }
            }
        }
        using (var select = Command(tx, """
            SELECT thread,due,deadline,since,failure,candidate,rechecked_active,new_signal_since FROM pending
            """))
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                string thread = reader.GetString(0);
                var check = new Check(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetBoolean(6), reader.IsDBNull(7) ? null : reader.GetInt64(7));
                if (IsThread(thread) && check.Valid(now) &&
                    (check.Failure is null || handled.Contains((thread, check.Failure))))
                    pending.Add(thread, check);
            }
        }
        Save(tx);
        tx.Commit();
    }

    private void Remember(string thread, string turn)
    {
        handled.Add((thread, turn));
        recent.Add((thread, turn, Now + RememberMs));
    }

    private void Save()
    {
        using var db = OpenState();
        using var tx = db.BeginTransaction();
        Save(tx);
        tx.Commit();
    }

    // Only the elected listener writes this small, short-lived checkpoint.
    // Commit the queue and duplicate protection together before any RPC write.
    private void Save(SqliteTransaction tx)
    {
        Execute(tx, "DELETE FROM pending; DELETE FROM recent;");
        foreach (var (thread, check) in pending)
            Execute(tx, """
                INSERT INTO pending VALUES($thread,$due,$deadline,$since,$failure,$candidate,$active,$signal)
                """, ("$thread", thread), ("$due", check.Due), ("$deadline", check.Deadline), ("$since", check.Since),
                ("$failure", check.Failure), ("$candidate", check.Candidate), ("$active", check.RecheckedActive),
                ("$signal", check.NewSignalSince));
        foreach (var (thread, turn, expires) in recent)
            Execute(tx, "INSERT OR REPLACE INTO recent VALUES($thread,$turn,$expires)",
                ("$thread", thread), ("$turn", turn), ("$expires", expires));
    }
}
