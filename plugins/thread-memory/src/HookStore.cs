using System.Globalization;
using Microsoft.Data.Sqlite;
using static SQLitePCL.raw;

namespace ThreadMemoryHook;

internal sealed class HookStore(string home)
{
    private const int SchemaVersion = 4;
    private const int DefaultBusyTimeoutMilliseconds = 1000;
    private readonly string database = Path.Combine(home, "state", "plugins", "thread-memory", "handoff.sqlite3");

    internal SqliteConnection? OpenRead() => OpenExisting(SqliteOpenMode.ReadOnly);

    internal SqliteConnection OpenWrite()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(database)!);
        SqliteConnection connection = Open(SqliteOpenMode.ReadWriteCreate);
        try
        {
            Migrate(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static long NowMicroseconds() => Microseconds(DateTime.UtcNow.Ticks);

    // A fork's recorded birth is rounded down to milliseconds. Preserve its
    // previous topic state if archiving takes place in that same millisecond.
    internal static long NextForkMillisecond(long microseconds)
    {
        long remainder = microseconds % 1000;
        return microseconds + (remainder < 0 ? -remainder : 1000 - remainder);
    }

    private static long Microseconds(long utcTicks)
    {
        long ticks = utcTicks - DateTime.UnixEpoch.Ticks;
        return ticks / 10 - (ticks % 10 < 0 ? 1 : 0);
    }

    internal static string FormatTimestamp(long microseconds) =>
        DateTime.UnixEpoch.AddTicks(checked(microseconds * 10))
            .ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    internal SqliteConnection? OpenExisting(SqliteOpenMode mode)
    {
        try
        {
            File.GetAttributes(database);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        SqliteConnection connection = Open(mode);
        try
        {
            int version = ReadVersion(connection);
            if (version == SchemaVersion)
                return connection;
            if (version is > 0 and < SchemaVersion)
            {
                if (mode == SqliteOpenMode.ReadWrite)
                {
                    Migrate(connection);
                    return connection;
                }
                connection.Dispose();
                using (var writable = Open(SqliteOpenMode.ReadWrite))
                    Migrate(writable);
                return Open(mode);
            }
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        connection.Dispose();
        return null;
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = DefaultBusyTimeoutMilliseconds / 1000,
        }.ToString());
        try
        {
            connection.Open();
            SqliteException.ThrowExceptionForRC(sqlite3_busy_timeout(connection.Handle!, DefaultBusyTimeoutMilliseconds),
                connection.Handle);
            if (mode != SqliteOpenMode.ReadOnly)
                RunScript(connection, "PRAGMA secure_delete = ON");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static int ReadVersion(SqliteConnection connection)
    {
        int prepared = sqlite3_prepare_v2(connection.Handle!, "PRAGMA user_version", out var statement);
        using var versionQuery = statement;
        SqliteException.ThrowExceptionForRC(prepared, connection.Handle);
        SqliteException.ThrowExceptionForRC(sqlite3_step(statement), connection.Handle);
        int version = sqlite3_column_int(statement, 0);
        if (version is < 0 or > SchemaVersion)
            throw new SqliteException($"Unsupported Thread Memory database schema version {version}. " +
                $"This plugin supports version {SchemaVersion}.", SQLITE_ERROR);
        return version;
    }

    private static void Migrate(SqliteConnection connection)
    {
        if (ReadVersion(connection) == SchemaVersion)
            return;
        InWriteTransaction(connection, () =>
        {
            int version = ReadVersion(connection);
            if (version == 0)
                RunScript(connection, SchemaV1);
            if (version < 2)
                RunScript(connection, SchemaV2);
            if (version < 3)
                RunScript(connection, SchemaV3);
            if (version < 4)
                RunScript(connection, SchemaV4);
        });
    }

    private static void InWriteTransaction(SqliteConnection connection, Action action)
    {
        RunScript(connection, "BEGIN IMMEDIATE");
        try
        {
            action();
            RunScript(connection, "COMMIT");
        }
        catch
        {
            sqlite3_exec(connection.Handle!, "ROLLBACK");
            throw;
        }
    }

    private static void RunScript(SqliteConnection connection, string script) =>
        SqliteException.ThrowExceptionForRC(sqlite3_exec(connection.Handle!, script), connection.Handle);

    private const string SchemaV1 = """
        CREATE TABLE handoffs (
            thread_id TEXT NOT NULL,
            window TEXT NOT NULL,
            summary TEXT,
            saved_at TEXT,
            PRIMARY KEY (thread_id, window)
        );
        CREATE TABLE handoff_history (
            revision INTEGER PRIMARY KEY,
            thread_id TEXT NOT NULL,
            window TEXT NOT NULL,
            summary TEXT NOT NULL,
            saved_at TEXT NOT NULL
        );
        CREATE INDEX handoff_history_thread ON handoff_history (thread_id);
        CREATE TRIGGER archive_handoff
        BEFORE UPDATE OF summary ON handoffs
        WHEN OLD.summary IS NOT NULL AND OLD.summary <> '' AND OLD.saved_at IS NOT NULL
        BEGIN
            INSERT INTO handoff_history (thread_id, window, summary, saved_at)
            VALUES (OLD.thread_id, OLD.window, OLD.summary, OLD.saved_at);
        END;
        CREATE TABLE memory_revisions (
            revision INTEGER PRIMARY KEY AUTOINCREMENT,
            thread_id TEXT NOT NULL,
            summary TEXT,
            updated_us INTEGER NOT NULL,
            effective_us INTEGER NOT NULL
        );
        CREATE INDEX memory_revisions_thread_time ON memory_revisions (thread_id, effective_us, revision);
        PRAGMA user_version = 1;
        """;

    private const string SchemaV2 = """
        CREATE TABLE topic_revisions (
            revision INTEGER PRIMARY KEY AUTOINCREMENT,
            thread_id TEXT NOT NULL,
            note_id TEXT NOT NULL,
            description TEXT NOT NULL,
            markdown TEXT NOT NULL,
            updated_us INTEGER NOT NULL,
            effective_us INTEGER NOT NULL
        );
        CREATE INDEX topic_revisions_thread_note_time ON topic_revisions
            (thread_id, note_id, effective_us, revision);
        CREATE TABLE topic_fork_initializations (
            thread_id TEXT PRIMARY KEY NOT NULL
        ) WITHOUT ROWID;
        INSERT INTO topic_fork_initializations (thread_id)
        SELECT DISTINCT thread_id FROM memory_revisions;
        PRAGMA user_version = 2;
        """;

    private const string SchemaV3 = """
        CREATE TABLE cleared_threads (thread_id TEXT PRIMARY KEY NOT NULL) WITHOUT ROWID;
        PRAGMA user_version = 3;
        """;

    private const string SchemaV4 = """
        ALTER TABLE topic_revisions ADD COLUMN archived INTEGER NOT NULL DEFAULT 0 CHECK (archived IN (0, 1));
        PRAGMA user_version = 4;
        """;
}
