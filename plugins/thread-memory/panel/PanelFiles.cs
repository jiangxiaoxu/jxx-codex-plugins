using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ThreadMemoryHook;

namespace ThreadMemoryPanel;

internal static class PanelFiles
{
    internal static string ThreadId(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: 36 } text &&
            Guid.TryParseExact(text, "D", out var id))
            return id.ToString("D");
        throw new InvalidDataException("Expected a thread UUID.");
    }

    internal static IEnumerable<string> SessionIndexThreads(string home)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(Path.Combine(home, "session_index.jsonl"), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            yield break; // Codex creates the optional index when it first saves a thread name.
        }
        using (stream)
        using (var reader = new StreamReader(stream, new UTF8Encoding(false, true)))
        {
            while (reader.ReadLine() is { } line)
            {
                using var record = JsonDocument.Parse(line);
                yield return ThreadId(SessionFiles.Property(record.RootElement, "id"));
            }
        }
    }

    internal static SqliteConnection OpenDatabase(string path, SqliteOpenMode mode, bool foreignKeys = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 1,
            ForeignKeys = foreignKeys ? true : null,
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
