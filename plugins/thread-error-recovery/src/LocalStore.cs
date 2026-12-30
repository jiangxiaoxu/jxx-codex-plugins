using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace ThreadErrorRecovery;

internal static class LocalStore
{
    internal static string DatabasePath(string home, string name)
    {
        using var process = Process.GetCurrentProcess();
        return Path.Combine(home, "state", "plugins", "thread-error-recovery", $"{name}-{process.SessionId}.sqlite");
    }

    internal static SqliteCommand Command(SqliteTransaction tx, string sql, params (string, object?)[] values)
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    internal static int Execute(SqliteTransaction tx, string sql, params (string, object?)[] values)
    {
        using var cmd = Command(tx, sql, values);
        return cmd.ExecuteNonQuery();
    }

}
