using System.Text.Json;
using ThreadErrorRecovery;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

try
{
    if (args is not ([] or ["--daemon"] or ["--daemon", "--home", _]))
        return 2;
    SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    var home = args.Length == 3 ? args[2] : Environment.GetEnvironmentVariable("CODEX_HOME");
    if (string.IsNullOrWhiteSpace(home))
        home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
    var manifest = Path.Combine(AppContext.BaseDirectory, "..", ".codex-plugin", "plugin.json");
    using var json = JsonDocument.Parse(File.ReadAllBytes(manifest));
    var version = Version.Parse(json.RootElement.GetProperty("version").GetString()!).ToString(3);
    Directory.SetCurrentDirectory(Directory.CreateDirectory(home).FullName);
    return args.Length == 0
        ? await Panel.RunAsync(home, version)
        : await Service.RunAsync(home, version);
}
catch (Exception error)
{
    Console.Error.WriteLine($"thread-error-recovery: {error.GetType().Name}: {error.Message}");
    return 1;
}
