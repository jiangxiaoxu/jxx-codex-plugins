using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Tomlyn;
using Tomlyn.Model;

namespace ThreadErrorRecovery;

internal static class ThreadLabels
{
    internal static string? Database(string home)
    {
        string file = Path.Combine(home, "config.toml");
        var config = File.Exists(file)
            ? TomlSerializer.Deserialize(File.ReadAllText(file), ConfigTomlContext.Default.TomlTable)
            : new TomlTable();
        if (config == null || config.TryGetValue("experimental_thread_store", out var store) &&
            (store is not TomlTable table || !table.TryGetValue("type", out var type) || !Equals(type, "local")))
            return null;

        bool configured = config.TryGetValue("sqlite_home", out var value);
        string? root = configured ? value as string : Environment.GetEnvironmentVariable("CODEX_SQLITE_HOME")?.Trim();
        if (string.IsNullOrEmpty(root)) return configured ? null : Path.Combine(home, "state_5.sqlite");
        if (root == "~" || root.StartsWith("~/") || root.StartsWith(@"~\"))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), root[1..].TrimStart('/', '\\'));
        // Relative environment paths depend on the app server's working directory.
        if (!configured && !Path.IsPathFullyQualified(root)) return null;
        return Path.Combine(home, root, "state_5.sqlite");
    }

    private readonly record struct Label(string? Name, string? Title, string? Nickname, string? Path);

    internal static void Enrich(string home, JsonArray rows)
    {
        try
        {
            if (rows.Count == 0 || Database(home) is not { } path || !File.Exists(path)) return;
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM pragma_table_info('threads')";
            var columns = new HashSet<string>();
            using (var schema = command.ExecuteReader())
                while (schema.Read()) columns.Add(schema.GetString(0));
            if (!columns.Contains("id")) return;
            string Column(string name) => columns.Contains(name) ? name : "NULL";
            string select = $"SELECT id, {Column("name")}, {Column("title")}, {Column("agent_nickname")}, {Column("agent_path")} FROM threads";
            var labels = new Dictionary<string, Label>();
            var ids = rows.SelectMany(row => new[] { row!["threadId"]!.GetValue<string>(), row["rootId"]!.GetValue<string>() });
            foreach (var batch in ids.Distinct().Chunk(400))
            {
                command.Parameters.Clear();
                var parameters = new string[batch.Length];
                for (int i = 0; i < batch.Length; i++)
                    parameters[i] = command.Parameters.AddWithValue($"@p{i}", batch[i]).ParameterName;
                command.CommandText = $"{select} WHERE id IN ({string.Join(",", parameters)})";
                using var reader = command.ExecuteReader();
                string? Text(int i) => (reader.GetValue(i) as string)?.Trim() is { Length: > 0 } text ? text : null;
                while (reader.Read()) labels[reader.GetString(0)] = new(Text(1), Text(2), Text(3), Text(4));
            }
            foreach (var row in rows)
            {
                var root = labels.GetValueOrDefault(row!["rootId"]!.GetValue<string>());
                var thread = labels.GetValueOrDefault(row["threadId"]!.GetValue<string>());
                string? Existing(string key) => row[key]?.GetValue<string>() is { Length: > 0 } text ? text : null;
                if ((root.Name ?? Existing("chatName") ?? root.Title) is string chat) row["chatName"] = chat;
                if ((thread.Nickname ?? thread.Name ?? Existing("name") ?? thread.Title) is string name) row["name"] = name;
                if (thread.Path != null) row["agentPath"] = thread.Path;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or TomlException or SqliteException or InvalidOperationException or InvalidCastException)
        {
            // The optional Codex index can be busy, unavailable or on a different schema.
        }
    }
}
