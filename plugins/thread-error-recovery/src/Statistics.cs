using static ThreadErrorRecovery.LocalStore;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace ThreadErrorRecovery;

internal sealed class Statistics(string home)
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly string path = DatabasePath(home, "statistics");

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 2 }.ToString());
        try
        {
            db.Open();
            using var version = db.CreateCommand();
            version.CommandText = "PRAGMA user_version";
            if ((long)version.ExecuteScalar()! == 0)
            {
                // The panel and listener can race on the very first open.
                using var tx = db.BeginTransaction();
                using var check = Command(tx, "PRAGMA user_version");
                if ((long)check.ExecuteScalar()! == 0) Initialize(tx);
                tx.Commit();
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static void Initialize(SqliteTransaction tx)
    {
        Execute(tx, """
            CREATE TABLE period(since INTEGER NOT NULL, reset INTEGER NOT NULL);
            CREATE TABLE threads(
                id TEXT PRIMARY KEY, root TEXT NOT NULL, kind TEXT NOT NULL DEFAULT 'unknown',
                chat_name TEXT NOT NULL DEFAULT '', name TEXT NOT NULL DEFAULT '', agent_path TEXT NOT NULL DEFAULT '',
                count INTEGER NOT NULL DEFAULT 0, last_at INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE turns(thread TEXT NOT NULL, turn TEXT NOT NULL, at INTEGER NOT NULL,
                PRIMARY KEY(thread,turn)) WITHOUT ROWID;
            CREATE INDEX recent_turns ON turns(at);
            CREATE TABLE ignored(id TEXT PRIMARY KEY, expires INTEGER NOT NULL);
            PRAGMA user_version=1;
            """);
        Execute(tx, "INSERT INTO period VALUES($since,0)", ("$since", Now));
    }

    private static void AddTurn(SqliteTransaction tx, string thread, string turn, long at)
    {
        if (Execute(tx, "INSERT OR IGNORE INTO turns VALUES($thread,$turn,$at)",
            ("$thread", thread), ("$turn", turn), ("$at", at)) == 0) return;
        Execute(tx, """
            INSERT INTO threads(id,root,count,last_at) VALUES($thread,$thread,1,$at)
            ON CONFLICT(id) DO UPDATE SET count=count+1, last_at=max(last_at,$at)
            """, ("$thread", thread), ("$at", at));
    }

    private static void Label(SqliteTransaction tx, string thread, JsonObject identity)
    {
        string Field(string key) => identity[key]?.GetValue<string>() ?? "";
        Execute(tx, """
            UPDATE threads SET root=$root, kind=$kind,
                chat_name=coalesce(nullif($chat,''),chat_name),
                name=coalesce(nullif($name,''),name),
                agent_path=coalesce(nullif($path,''),agent_path)
            WHERE id=$thread
            """, ("$root", Field("rootId")), ("$kind", Field("kind")), ("$chat", Field("chatName")),
            ("$name", Field("name")), ("$path", Field("agentPath")), ("$thread", thread));
    }

    internal void Record(string thread, string? turn, JsonObject? identity, long? completedAt, long? observedAt)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        if (turn != null)
        {
            using var blocked = Command(tx, """
                SELECT (reset AND ($observed < since OR $completed < since / 1000))
                    OR EXISTS(SELECT 1 FROM ignored WHERE id=$id AND expires>$now) FROM period
                """, ("$observed", observedAt ?? long.MaxValue), ("$completed", completedAt ?? long.MaxValue),
                ("$id", thread + "/" + turn), ("$now", Now));
            if ((long)blocked.ExecuteScalar()! != 0) return;
            AddTurn(tx, thread, turn, Now);
        }
        if (identity != null) Label(tx, thread, identity);
        tx.Commit();
    }

    internal JsonObject Snapshot(bool reset)
    {
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: !reset);
            if (reset)
                Execute(tx, """
                    DELETE FROM ignored WHERE expires <= $now;
                    INSERT OR REPLACE INTO ignored SELECT thread || '/' || turn, at + 300000
                        FROM turns WHERE at > $now - 300000;
                    DELETE FROM turns;
                    DELETE FROM threads;
                    UPDATE period SET since=$now, reset=1;
                    """, ("$now", Now));
            using var since = Command(tx, "SELECT since FROM period");
            var rows = new JsonArray();
            var result = new JsonObject
            {
                ["since"] = (long)since.ExecuteScalar()!, ["rows"] = rows,
                ["total"] = 0L, ["main"] = 0L, ["subagent"] = 0L, ["unknown"] = 0L,
            };
            using var cmd = Command(tx, """
                SELECT id,root,kind,chat_name,name,agent_path,count,last_at FROM threads ORDER BY last_at DESC,id
                """);
            var names = new Dictionary<string, string>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    string root = reader.GetString(1), kind = reader.GetString(2);
                    long count = reader.GetInt64(6);
                    if (reader.GetString(3) is { Length: > 0 } title) names.TryAdd(root, title);
                    result[kind] = result[kind]!.GetValue<long>() + count;
                    result["total"] = result["total"]!.GetValue<long>() + count;
                    rows.Add((JsonNode)new JsonObject
                    {
                        ["threadId"] = reader.GetString(0), ["rootId"] = root, ["kind"] = kind,
                        ["name"] = reader.GetString(4), ["agentPath"] = reader.GetString(5),
                        ["count"] = count, ["lastAt"] = reader.GetInt64(7),
                    });
                }
            }
            tx.Commit();
            foreach (var row in rows)
                row!["chatName"] = names.GetValueOrDefault(row["rootId"]!.GetValue<string>(), "");
            if (rows.Count > 0) ThreadLabels.Enrich(home, rows);
            return result;
        }
        catch (Exception error)
        {
            return new JsonObject { ["error"] = $"Statistics unavailable ({error.GetType().Name})." };
        }
    }
}
