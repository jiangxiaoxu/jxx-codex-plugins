using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;

namespace ThreadErrorRecovery;

[TomlSerializable(typeof(TomlTable))]
[TomlSourceGenerationOptions(DuplicateKeyHandling = TomlDuplicateKeyHandling.Error)]
internal partial class ConfigTomlContext : TomlSerializerContext;

internal static class Service
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private const string Plugin = "thread-error-recovery";

    private sealed class Scope(string home)
    {
        private static readonly int Session = Process.GetCurrentProcess().SessionId;
        private static string Digest(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        private readonly string directory = Directory.CreateDirectory(Path.Combine(home, "state", "plugins", Plugin)).FullName;
        internal readonly string Owner = @"Local\CodexThreadErrorRecovery-" + Digest(home);
        internal readonly string Pipe = $"CodexThreadErrorRecovery-{Session}-{Digest(home)}";
        internal string Paused => Path.Combine(directory, $"stopped-{Session}");
        internal string Gate => Path.Combine(directory, $"control-{Session}.lock");

        private readonly FileInfo config = new(Path.Combine(home, "config.toml"));
        private (DateTime modified, long size)? previous;
        private bool enabled;

        internal bool? Enabled()
        {
            config.Refresh();
            if (!config.Exists)
            {
                previous = null;
                return null;
            }
            var stamp = (config.LastWriteTimeUtc, config.Length);
            if (previous == stamp) return enabled;
            var root = TomlSerializer.Deserialize(File.ReadAllText(config.FullName), ConfigTomlContext.Default.TomlTable);
            static TomlTable? Child(TomlTable? table, string key) =>
                table?.TryGetValue(key, out var item) == true ? item as TomlTable : null;
            static bool? Active(TomlTable? table) =>
                table?.TryGetValue("enabled", out var flag) == true ? flag is true : null;
            var plugins = Child(root, "plugins");
            var plugin = Child(plugins, Plugin + "@jxx-codex-plugins");
            enabled = plugin is not null && (Active(plugin) ?? Active(Child(plugins, "_default")) ?? true)
                && Active(Child(Child(plugin, "mcp_servers"), Plugin)) != false;
            previous = stamp;
            return enabled;
        }
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private sealed class Monitor(string version)
    {
        private readonly long started = Now;
        private readonly JsonArray history = [];
        private string status = "connecting", message = "";
        private long? offline = Environment.TickCount64;

        internal bool Expired
        {
            get { lock (history) return Environment.TickCount64 - offline >= 60_000; }
        }

        internal void Report(string name, string thread, string detail)
        {
            lock (history)
            {
                if (name == "connected")
                {
                    status = "listening";
                    offline = null;
                }
                if (name == "disconnected")
                {
                    status = name;
                    offline ??= Environment.TickCount64;
                }
                message = detail;
                history.Insert(0, new JsonObject { ["at"] = Now, ["event"] = name, ["threadId"] = thread, ["detail"] = detail });
                if (history.Count > 50) history.RemoveAt(50);
            }
        }

        internal JsonObject Snapshot()
        {
            lock (history)
                return new JsonObject
                {
                    ["status"] = status, ["pid"] = Environment.ProcessId, ["version"] = version,
                    ["startedAt"] = started, ["message"] = message, ["history"] = history.DeepClone(),
                };
        }
    }

    private static async Task ServeAsync(Scope scope, Monitor monitor, CancellationTokenSource stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(scope.Pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
            await pipe.WaitForConnectionAsync(stop.Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(2000);
            try
            {
                byte[] command = new byte[1];
                await pipe.ReadExactlyAsync(command, timeout.Token);
                if (command[0] == 1)
                {
                    stop.Cancel();
                    return;
                }
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(monitor.Snapshot().ToJsonString()), timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
    }

    private static async Task<JsonObject?> QueryAsync(Scope scope, bool stop = false)
    {
        using var client = new NamedPipeClientStream(".", scope.Pipe, PipeDirection.InOut, Options);
        try { await client.ConnectAsync(80); }
        catch (TimeoutException) { return null; }
        using var timeout = new CancellationTokenSource(2500);
        await client.WriteAsync(new byte[] { stop ? (byte)1 : (byte)0 }, timeout.Token);
        return stop ? null : (await JsonNode.ParseAsync(client, cancellationToken: timeout.Token))?.AsObject();
    }

    // Serialize panel operations across MCP hosts, including the gap between
    // launching a daemon and publication of its first status.
    private static async Task<FileStream> LockAsync(Scope scope, TaskCompletionSource? launched)
    {
        long until = Environment.TickCount64 + 20_000;
        while (true)
        {
            try { return File.Open(scope.Gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32 && Environment.TickCount64 < until)
            {
                // A concurrent controller already owns the startup slot. Let this
                // host return its catalog while it waits to check the result.
                launched?.TrySetResult();
                await Task.Delay(50);
            }
        }
    }

    internal static async Task<JsonObject> RequestAsync(string home, string version, string action,
        TaskCompletionSource? launched = null)
    {
        JsonObject Inactive(string message, string status = "stopped") => new()
        {
            ["status"] = status, ["pid"] = 0, ["version"] = version, ["startedAt"] = 0,
            ["message"] = message, ["history"] = new JsonArray(),
        };
        try
        {
            var scope = new Scope(home);
            using var gate = await LockAsync(scope, launched);
            var current = await QueryAsync(scope);
            if (action == "status")
                return current ?? Inactive(File.Exists(scope.Paused) ? "Stopped manually." : "Not running.");
            if (action == "stop")
                File.WriteAllText(scope.Paused, "");
            else if (action is "start" or "restart")
                File.Delete(scope.Paused);
            else if (action != "ensure")
                return Inactive("Unknown action.", "error");

            int Compare(JsonObject snapshot) => Version.Parse(snapshot["version"]!.GetValue<string>()).CompareTo(Version.Parse(version));
            if (action == "restart" && current != null && Compare(current) > 0)
                return Inactive("A newer listener is running. Restart from the updated panel.", "error");
            if (current != null && action is "stop" or "restart")
            {
                await QueryAsync(scope, stop: true);
                long deadline = Environment.TickCount64 + 15_000;
                while (Owned(scope))
                {
                    if (Environment.TickCount64 >= deadline) return Inactive("Listener did not stop in time.", "error");
                    await Task.Delay(40);
                }
                current = null;
            }
            if (action == "stop" || File.Exists(scope.Paused)) return Inactive("Stopped manually.");
            if (current != null && Compare(current) >= 0) return current;
            if (scope.Enabled() == false) return Inactive("Plugin disabled or uninstalled.");

            await ServiceLauncher.LaunchAsync(home);
            launched?.TrySetResult();
            long until = Environment.TickCount64 + 15_000;
            do
            {
                await Task.Delay(50);
                var next = await QueryAsync(scope);
                if (next != null && Compare(next) >= 0) return next;
            } while (Environment.TickCount64 < until);
            return Inactive("Listener startup timed out.", "error");
        }
        catch (Exception ex)
        {
            return Inactive($"Listener control failed ({ex.GetType().Name}).", "error");
        }
        finally { launched?.TrySetResult(); }
    }

    private static bool Acquire(Mutex mutex, int timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }

    private static bool Owned(Scope scope)
    {
        using var owner = new Mutex(false, scope.Owner);
        if (!Acquire(owner, 0)) return true;
        owner.ReleaseMutex();
        return false;
    }

    // Ownership is thread-affine. Keep it on one thread through watcher shutdown
    // and state flush. The object names and two-slot version page are shared
    // with previous releases so a live Python listener can also yield safely.
    internal static Task<int> RunAsync(string home, string version) =>
        Task.Factory.StartNew(() => Run(home, version), TaskCreationOptions.LongRunning);

    private static int Run(string home, string version)
    {
        var scope = new Scope(home);
        bool? enabled = scope.Enabled();
        if (enabled == false || File.Exists(scope.Paused)) return 0;
        var release = Version.Parse(version);
        using var owner = new Mutex(false, scope.Owner);
        using var election = new Mutex(false, scope.Owner + "-election");
        using var handoff = new EventWaitHandle(false, EventResetMode.AutoReset, scope.Owner + "-handoff");
        using var page = MemoryMappedFile.CreateOrOpen(scope.Owner + "-version", 25);
        using var view = page.CreateViewAccessor(0, 25);
        WatcherConnection? prepared = null;
        bool acquired = false;
        try
        {
            if (!Acquire(election, 20_000)) return 1;
            try
            {
                int slot = view.ReadByte(0);
                int offset = 1 + slot * 12;
                var current = new Version(view.ReadInt32(offset), view.ReadInt32(offset + 4), view.ReadInt32(offset + 8));
                if (current > release) return 0;
                acquired = Acquire(owner, 0);
                if (!acquired)
                {
                    if (current == release || current == new Version(0, 0, 0)) return 0;
                    // Buffer incoming notifications before the previous owner
                    // disconnects. A failed probe leaves its connection intact.
                    prepared = new WatcherConnection();
                    prepared.ConnectAsync(home, CancellationToken.None).GetAwaiter().GetResult();
                    handoff.Set();
                    acquired = Acquire(owner, 20_000);
                    if (!acquired) return 1;
                }
                handoff.Reset();
                offset = 1 + (1 - slot) * 12;
                view.Write(offset, release.Major);
                view.Write(offset + 4, release.Minor);
                view.Write(offset + 8, release.Build);
                view.Write(0, (byte)(1 - slot));
            }
            finally { election.ReleaseMutex(); }

            if (!File.Exists(scope.Paused))
                ListenAsync(home, scope, version, enabled, handoff, prepared).GetAwaiter().GetResult();
            return 0;
        }
        finally
        {
            if (acquired) owner.ReleaseMutex();
            prepared?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static async Task ListenAsync(string home, Scope scope, string version, bool? enabled,
        EventWaitHandle handoff, WatcherConnection? prepared)
    {
        using var stop = new CancellationTokenSource();
        var monitor = new Monitor(version);
        var server = ServeAsync(scope, monitor, stop);
        var watcher = new Watcher(home, monitor.Report).RunAsync(stop.Token, prepared);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
            int ticks = 0;
            while (!server.IsCompleted && !watcher.IsCompleted && await timer.WaitForNextTickAsync())
            {
                if (handoff.WaitOne(0) || monitor.Expired) break;
                if (++ticks % 5 != 0) continue;
                if (File.Exists(scope.Paused)) break;
                try
                {
                    bool? configured = scope.Enabled();
                    if (configured == false || (enabled == true && configured == null)) break;
                    enabled = configured;
                }
                catch (Exception ex) when (ex is IOException or TomlException or UnauthorizedAccessException)
                {
                    // The host can be replacing its configuration. Retry next tick.
                }
            }
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(server, watcher); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
