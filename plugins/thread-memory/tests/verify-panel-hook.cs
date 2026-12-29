#:property PublishAot=false

using System.Diagnostics;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length > 1)
{
    Console.Error.WriteLine("Usage: dotnet run --file verify-panel-hook.cs -- [panel.exe]");
    return 2;
}

const string market = "jxx-codex-plugins";
const string source = "https://github.com/jiangxiaoxu/jxx-codex-plugins.git";
const string pluginId = "thread-memory@" + market;
const string key = pluginId + ":hooks/hooks.json:post_tool_use:0:0";
const string manifest = ".codex-plugin/plugin.json", hooks = "hooks/hooks.json", panel = "bin/Thread-Memory-Panel.exe";
string plugin = PluginDirectory();
string version = ReadJson(Path.Combine(plugin, manifest))["version"]!.GetValue<string>();
string newer = $"{Version.Parse(version).Major + 1}.0.0";
string command = ReadJson(Path.Combine(plugin, hooks))["hooks"]!["PostToolUse"]![0]!["hooks"]![0]!["command"]!.GetValue<string>();
string home = Directory.CreateTempSubdirectory("tm-").FullName;
string installed = Path.Combine(home, "plugins", "cache", market, "thread-memory", version);
string checkout = Path.Combine(home, ".tmp", "marketplaces", market);
string snapshot = Path.Combine(checkout, "plugins", "thread-memory");
string config = Path.Combine(home, "config.toml");
string declaration = Hash('a');
string marketConfig = $"[marketplaces.{market}]\nsource_type = \"git\"\nsource = \"{source}\"\n";
string enabledConfig = marketConfig + $"[plugins.\"{pluginId}\"]\nenabled = true\n";
string trustedConfig = enabledConfig + $"[hooks.state.\"{key}\"]\ntrusted_hash = \"{declaration}\"\ntrusted_content_hash = \"{Hash('c')}\"\n";
var hook = new JsonObject
{
    ["key"] = key, ["pluginId"] = pluginId, ["source"] = "plugin", ["sourcePath"] = Path.GetFullPath(hooks, installed),
    ["eventName"] = "postToolUse", ["handlerType"] = "command", ["matcher"] = ".*", ["async"] = true, ["timeoutSec"] = 10,
    ["command"] = command,
    ["enabled"] = true, ["isManaged"] = false, ["trustStatus"] = "untrusted", ["currentHash"] = declaration + "/" + Hash('b'),
};
var check = new { action = "check" };
int connections = 0, writes = 0, upgrades = 0, changeAfterLists = 0, missingLists = 0;
var listTimes = new List<long>();
string? dropReply = null;
Action? afterMissing = null;
TaskCompletionSource? startupStarted = null;
var finishStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int responsiveClients = 0;
var upgradeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var finishUpgrade = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
string serverHome = home, writeStatus = "ok";
bool confirm = true, partialUpgrade = false, modern = false;
try
{
    foreach (string file in new[] { manifest, hooks, panel, "bin/Thread-Memory.exe" })
    {
        string path = file == panel && args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(plugin, file);
        File.Copy(path, Target(installed, file));
        File.Copy(path, Target(snapshot, file));
    }
    const string catalog = ".agents/plugins/marketplace.json";
    File.Copy(Path.GetFullPath(catalog, Path.Combine(plugin, "../..")), Target(checkout, catalog));
    string revision = new('a', 40);
    File.WriteAllText(Target(checkout, ".git/HEAD"), revision + "\n");
    File.WriteAllText(Target(checkout, ".codex-marketplace-install.json"), JsonSerializer.Serialize(
        new { source_type = "git", source, revision, ref_name = (string?)null, sparse_paths = Array.Empty<string>() }));
    File.WriteAllText(config, marketConfig);

    using var stop = new CancellationTokenSource();
    using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    listener.Bind(new UnixDomainSocketEndPoint(Target(home, "app-server-control/app-server-control.sock")));
    listener.Listen(4);
    Task service = Serve(listener, stop.Token);
    try
    {
        await RunPanel();
        File.WriteAllText(config, enabledConfig.Replace("enabled = true", "enabled = false"));
        await RunPanel();
        Check(connections == 0 && writes == 0, "Startup contacted the daemon without an enabled plugin.");
        File.WriteAllText(config, marketConfig);
        await RunPanel(FirstApproval);
        foreach (bool useDiscovery in new[] { false, true })
        {
            modern = useDiscovery;
            await VerifyStartup();
            await VerifyStartupRetries();
        }
        File.WriteAllText(config, marketConfig);
        hook["trustStatus"] = "untrusted";
        await RunPanel(SharedReviews);
        File.WriteAllText(config, trustedConfig);
        modern = false;
        await RunPanel(VerifyUpdates);
    }
    finally
    {
        stop.Cancel();
        try { await service; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
    Console.WriteLine("Thread Memory panel hook and marketplace checks passed.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}
finally
{
    Directory.Delete(home, recursive: true);
}

async Task FirstApproval(Call call)
{
    await call(check, "review");
    foreach (object invalid in new object[] { new { action = "approve" }, new { action = "other" }, new { action = 1 },
        new { action = "set_auto", enabled = true }, new { action = "check", key = "other" } })
        await call(invalid, "error");
    var review = await call(check, "review");
    var approve = Approve(review);
    await call(new { action = "approve", review_id = review["review_id"], currentHash = Hash('c') }, "error");
    hook["enabled"] = false;
    await call(approve, "disabled");
    hook["enabled"] = true;
    approve = Approve(await call(check, "review"));
    changeAfterLists = 2;
    await call(approve, "unavailable");
    approve = Approve(await call(check, "review"));
    hook["currentHash"] = declaration + "/" + Hash('c');
    await call(approve, "review");
    review = await call(check, "review");
    await call(Approve(review), "approved", write: true);
    await call(check, "trusted");
}

async Task SharedReviews(Call call)
{
    // Two views use one MCP process. A failed approval consumes only its own review.
    var first = Approve(await call(check, "review"));
    var second = Approve(await call(check, "review"));
    confirm = false;
    await call(first, "unavailable", write: true);
    confirm = true;
    await call(first, "review");
    await call(second, "approved", write: true);

    hook["trustStatus"] = "untrusted";
    first = Approve(await call(check, "review"));
    second = Approve(await call(check, "review"));
    hook["currentHash"] = declaration + "/" + Hash('c');
    var fresh = Approve(await call(first, "review"));
    await call(second, "review");
    await call(fresh, "approved", write: true);

    // Abandoned reviews are bounded. Eviction keeps the newest review usable.
    hook["trustStatus"] = "untrusted";
    first = Approve(await call(check, "review"));
    for (int i = 0; i < 64; i++)
        second = Approve(await call(check, "review"));
    await call(first, "review");
    await call(second, "approved", write: true);
}

async Task VerifyStartup()
{
    // Exercise MCP discovery without opening the app or creating a preference file.
    hook["trustStatus"] = "untrusted";
    int before = writes;
    File.WriteAllText(config, enabledConfig + $"[hooks.state.\"{key}\"]\nenabled = false\n");
    await RunPanel();
    File.WriteAllText(config, enabledConfig);
    hook["enabled"] = false;
    await RunPanel();
    hook["enabled"] = true;
    hook["isManaged"] = true;
    await RunPanel();
    hook["isManaged"] = false;
    hook["command"] = "other";
    await RunPanel();
    hook["command"] = command;
    string snapshotHook = Path.Combine(snapshot, hooks);
    File.AppendAllText(snapshotHook, " ");
    await RunPanel();
    File.Copy(Path.Combine(installed, hooks), snapshotHook, overwrite: true);
    // An option invisible in hooks/list must still block first approval, even
    // if the marketplace checkout contains the same unexpected declaration.
    string installedHook = Path.Combine(installed, hooks);
    var original = File.ReadAllBytes(installedHook);
    var changed = ReadJson(installedHook);
    changed["hooks"]!["PostToolUse"]![0]!["hooks"]![0]!["includeWorkspaceRoots"] = true;
    File.WriteAllText(installedHook, changed.ToJsonString());
    File.Copy(installedHook, snapshotHook, overwrite: true);
    await RunPanel();
    File.WriteAllBytes(installedHook, original);
    File.WriteAllBytes(snapshotHook, original);
    Check(writes == before, "Startup approved a disabled, managed, changed or mismatched hook.");

    // A failed check must not suppress the next startup. Duplicate notifications must not retry it.
    int previous = connections;
    serverHome = checkout;
    await RunPanel();
    serverHome = home;
    Check(connections == previous + 1 && writes == before, "Unexpected startup behavior after a daemon home mismatch.");
    await RunPanel(expectApprovalAtDiscovery: true);
    Check(writes == before + 1 && (string?)hook["trustStatus"] == "trusted",
        "Startup did not approve the verified untrusted hook without a prior approval.");
    Check(File.ReadAllText(config) == enabledConfig, "Startup edited config.toml directly.");

    // Model the previous version's native trust record and a changed bundle.
    hook["trustStatus"] = "modified";
    hook["currentHash"] = declaration + "/" + Hash('d');
    await RunPanel();
    Check(writes == before + 1, "A missing local approval for a modified hook is not a first install.");
    File.WriteAllText(config, trustedConfig.Replace(declaration, Hash('f')));
    await RunPanel();
    Check(writes == before + 1, "Startup approved a changed declaration.");
    File.WriteAllText(config, trustedConfig);
    previous = connections;
    int priorLists = listTimes.Count;
    startupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    finishStartup = new(TaskCreationOptions.RunContinuationsAsynchronously);
    responsiveClients = 0;
    await Task.WhenAll(RunPanel(), RunPanel());
    startupStarted = null;
    Check(connections == previous + 1 && listTimes.Count == priorLists + 3 && writes == before + 2
        && (string?)hook["trustStatus"] == "trusted", "Expected a single verified and confirmed approval across MCP startups.");
    Check(upgrades == 0 && File.ReadAllText(config) == trustedConfig, "Startup upgraded the marketplace or edited config.toml directly.");
    Check(!File.Exists(Path.Combine(home, "state", "plugins", "thread-memory", "auto-approve-usage-hook")),
        "Automatic approval created a preference file.");
}

async Task VerifyStartupRetries()
{
    async Task Expect(string scenario, int reads, bool write = false, bool discovery = false)
    {
        hook["trustStatus"] = "modified";
        int beforeLists = listTimes.Count, beforeWrites = writes;
        await RunPanel(expectApprovalAtDiscovery: discovery);
        Check(listTimes.Count == beforeLists + reads && writes == beforeWrites + (write ? 1 : 0),
            $"{scenario}: got {listTimes.Count - beforeLists} hook reads and {writes - beforeWrites} writes.");
    }

    missingLists = 2;
    int first = listTimes.Count;
    await Expect("Delayed hook registration", reads: 5, write: true, discovery: true);
    // Allow clock granularity while catching both immediate retries and a missing backoff.
    Check(listTimes[first + 1] - listTimes[first] >= 250 && listTimes[first + 2] - listTimes[first + 1] >= 850,
        "Expected delayed retries after approximately 300 ms and 900 ms.");
    missingLists = 4;
    await Expect("Persistently missing hook", reads: 3);
    missingLists = 0;

    hook["key"] = key + ":1";
    await Expect("Wrong key for the target plugin", reads: 1);
    hook["key"] = key;
    missingLists = 1;
    afterMissing = () => File.WriteAllText(config, trustedConfig.Replace("enabled = true", "enabled = false"));
    await Expect("Plugin disabled between attempts", reads: 1);
    File.WriteAllText(config, trustedConfig);
    missingLists = 1;
    afterMissing = () => hook["pluginId"] = "other";
    await Expect("Different plugin registered on retry", reads: 2);
    hook["pluginId"] = pluginId;

    dropReply = "hooks/list";
    await Expect("Lost initial hook response", reads: 4, write: true);
    // Losing the response to a write permits a readback only, even if trust did not change.
    foreach (bool applied in new[] { false, true })
    {
        int before = connections;
        confirm = applied;
        dropReply = "config/batchWrite";
        await Expect($"Lost write response (applied={applied})", reads: 3, write: true);
        Check(connections == before + 2 && (string?)hook["trustStatus"] == (applied ? "trusted" : "modified"),
            "Expected one reconnection to check the uncertain write.");
    }
}

async Task VerifyUpdates(Call call)
{
    await call(check, "trusted");
    missingLists = 1;
    int before = listTimes.Count;
    await call(check, "unavailable");
    Check(listTimes.Count == before + 1, "An interactive check retried a missing hook.");
    hook["trustStatus"] = "modified";
    hook["currentHash"] = declaration + "/" + Hash('e');
    await call(new { marketplaceName = "other" }, "error", update: Update.Reject);
    await call(new { }, "current", update: Update.Send);
    partialUpgrade = true;
    await call(new { }, "unavailable", update: Update.Send);
    partialUpgrade = false;
    hook["enabled"] = false;
    await call(check, "disabled");
    hook["enabled"] = true;
    hook["isManaged"] = true;
    await call(check, "managed");
    hook["isManaged"] = false;
    serverHome = checkout;
    await call(check, "unavailable");
    serverHome = home;

    foreach (var (field, value) in new[] { ("command", "other"), ("pluginId", "other"), ("sourcePath", Path.Combine(snapshot, hooks)),
        ("currentHash", "invalid"), ("key", key + ":1") })
    {
        var original = hook[field];
        hook[field] = value;
        await call(check, "unavailable");
        hook[field] = original;
    }
    File.WriteAllText(config, trustedConfig.Replace(declaration, Hash('f')));
    await call(check, "review");
    File.WriteAllText(config, trustedConfig.Replace(source, source + ".other"));
    await call(check, "review");
    await call(new { }, "unavailable", update: Update.Reject);
    File.WriteAllText(config, marketConfig);
    await call(check, "review");
    File.WriteAllText(config, trustedConfig);

    string head = Path.Combine(checkout, ".git/HEAD");
    string snapshotManifest = Path.Combine(snapshot, manifest);
    string cli = Path.Combine(snapshot, "bin/Thread-Memory.exe");
    foreach (string file in new[] { head, snapshotManifest, cli })
    {
        byte[] original = File.ReadAllBytes(file);
        if (file == head) File.WriteAllText(file, new string('b', 40));
        if (file == snapshotManifest) File.WriteAllText(file, File.ReadAllText(file).Replace(version, newer));
        if (file == cli)
        {
            using var executable = File.OpenWrite(file);
            executable.WriteByte((byte)(original[0] ^ 1));
        }
        await call(check, "review");
        if (file == cli) await call(new { }, "unavailable", update: Update.Send);
        File.WriteAllBytes(file, original);
    }

    changeAfterLists = 2;
    await call(check, "unavailable");
    writeStatus = "okOverridden";
    await call(check, "unavailable", write: true);
    writeStatus = "ok";
    confirm = false;
    await call(check, "unavailable", write: true);
    confirm = true;
    await call(check, "approved", write: true);
    await call(check, "trusted");

    // The marketplace may already have advanced while the new cache entry is still being populated.
    File.WriteAllText(snapshotManifest, File.ReadAllText(snapshotManifest).Replace(version, newer));
    var pending = await call(new { }, "pending", update: Update.Send);
    string newCache = Path.Combine(Path.GetDirectoryName(installed)!, newer);
    foreach (string file in Directory.EnumerateFiles(snapshot, "*", SearchOption.AllDirectories))
        File.Copy(file, Target(newCache, Path.GetRelativePath(snapshot, file)));
    var updated = await call(new { }, "updated", update: Update.Send);
    foreach (var result in new[] { pending, updated })
        Check(result["message"]!.GetValue<string>().Contains(newer), $"Missing marketplace version: {result}");
}

async Task RunPanel(Func<Call, Task>? verify = null, bool expectApprovalAtDiscovery = false)
{
    var info = new ProcessStartInfo(Path.Combine(installed, panel))
    {
        WorkingDirectory = installed, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
    };
    info.Environment["CODEX_HOME"] = info.Environment["CODEX_SQLITE_HOME"] = home;
    info.Environment.Remove("CODEX_THREAD_ID");
    if (modern) info.Environment["CODEX_MCP_PROTOCOL_VERSION"] = "2026-07-28";
    else info.Environment.Remove("CODEX_MCP_PROTOCOL_VERSION");
    using var process = Process.Start(info)!;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var errors = process.StandardError.ReadToEndAsync();
    int id = 0;
    try
    {
        const string initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
        if (modern)
            await Request("server/discover", new { });
        else
        {
            await Request("initialize", new { protocolVersion = "2025-11-25" });
            await process.StandardInput.WriteLineAsync(initialized);
        }
        if (verify != null || expectApprovalAtDiscovery)
        {
            // Desktop can release a discovery process immediately after receiving the catalog.
            await Request("tools/list", new { }).WaitAsync(TimeSpan.FromSeconds(5));
            if (expectApprovalAtDiscovery)
                Check((string?)hook["trustStatus"] == "trusted", "Approval was unfinished when discovery returned.");
            if (modern && expectApprovalAtDiscovery)
            {
                // Reusing a settled connection must not start another hook check.
                await Request("server/discover", new { });
                await Request("tools/list", new { });
            }
            if (verify != null) await verify(Invoke);
        }
        else
        {
            if (modern) await Request("server/discover", new { });
            else await process.StandardInput.WriteLineAsync(initialized);
            await process.StandardInput.FlushAsync(timeout.Token);
            if (startupStarted != null)
            {
                // Hold hooks/list until both processes answer ping and return the catalog within a bounded time.
                await startupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Request("ping", new { }).WaitAsync(TimeSpan.FromSeconds(5));
                await Request("tools/list", new { }).WaitAsync(TimeSpan.FromSeconds(5));
                if (Interlocked.Increment(ref responsiveClients) == 2) finishStartup.TrySetResult();
            }
        }
        process.StandardInput.Close();
        await process.WaitForExitAsync(timeout.Token);
        Check(process.ExitCode == 0 && (await errors).Length == 0, $"Panel exited with errors: {await errors}");
        Check((await process.StandardOutput.ReadToEndAsync()).Length == 0, "Unexpected MCP output after initialization.");
    }
    finally
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    async Task<JsonNode> Request(string method, object parameters, bool verifyResponsiveness = false)
    {
        int requestId = ++id;
        var request = new { jsonrpc = "2.0", id = requestId, method, @params = parameters };
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
        await process.StandardInput.FlushAsync(timeout.Token);
        if (verifyResponsiveness)
        {
            // The daemon holds the first upgrade until the panel answers a later MCP request.
            try
            {
                await upgradeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Request("ping", new { }).WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { finishUpgrade.TrySetResult(); }
        }
        string line = await process.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new Exception(await errors);
        var reply = JsonNode.Parse(line)!;
        Check((int?)reply["id"] == requestId && reply["result"] != null, $"Unexpected MCP response: {line}");
        return reply["result"]!;
    }

    async Task<JsonNode> Invoke(object arguments, string status, bool write, Update update)
    {
        string before = File.ReadAllText(config);
        int expectedWrites = writes + (write ? 1 : 0);
        int expectedUpgrades = upgrades + (update == Update.Send ? 1 : 0);
        string name = update == Update.None ? "handoff_hook" : "handoff_update";
        var result = await Request("tools/call", new { name, arguments }, verifyResponsiveness: status == "current");
        Check(File.ReadAllText(config) == before, "The panel must not edit config.toml directly.");
        var data = result["structuredContent"]!;
        string? actual = (bool?)result["isError"] == true ? "error" : (string?)data["status"];
        Check(status == actual && (actual == "error" || data["auto_enabled"] == null)
            && writes == expectedWrites && upgrades == expectedUpgrades,
            $"Expected {status} ({expectedWrites} writes, {expectedUpgrades} upgrades) for {arguments}, got {result} ({writes}, {upgrades}).");
        if (actual is "review" or "trusted" or "approved")
            Check((string?)data["version"] == version && !string.IsNullOrWhiteSpace((string?)data["message"]), $"Missing details: {data}");
        if (actual != "review")
            Check(data["review_id"] == null, $"Unexpected approval token: {data}");
        return data;
    }
}

object Respond(string method, JsonNode? parameters)
{
    switch (method)
    {
        case "initialize": return new { codexHome = serverHome };
        case "hooks/list":
            listTimes.Add(Environment.TickCount64);
            if (changeAfterLists > 0 && --changeAfterLists == 0) hook["currentHash"] = declaration + "/" + Hash('f');
            string cwd = (string)parameters!["cwds"]![0]!;
            Check(cwd == installed, $"Unexpected hook scope: {cwd}");
            JsonObject[] available = [hook];
            if (missingLists > 0)
            {
                missingLists--;
                available = [];
                afterMissing?.Invoke();
                afterMissing = null;
            }
            return new { data = new[] { new { cwd, hooks = available, warnings = Array.Empty<string>(), errors = Array.Empty<string>() } } };
        case "config/batchWrite":
            writes++;
            var edit = parameters!["edits"]!.AsArray().Single()!;
            Check((string?)edit["keyPath"] == $"hooks.state.\"{key}\".trusted_hash" && (string?)edit["mergeStrategy"] == "upsert"
                && (string?)edit["value"] == (string?)hook["currentHash"] && (bool?)parameters["reloadUserConfig"] == true
                && (string?)parameters["filePath"] == config, $"Unexpected trust write: {parameters}");
            if (confirm && writeStatus == "ok") hook["trustStatus"] = "trusted";
            return new { status = writeStatus };
        case "marketplace/upgrade":
            upgrades++;
            Check((string?)parameters!["marketplaceName"] == market, $"Unexpected marketplace: {parameters}");
            if (partialUpgrade)
                return new { selectedMarketplaces = new[] { market }, upgradedRoots = new[] { checkout },
                    errors = new[] { new { marketplaceName = market, message = "Cache refresh failed" } } };
            return new { selectedMarketplaces = new[] { market }, upgradedRoots = Array.Empty<string>(), errors = Array.Empty<string>() };
        default: throw new Exception($"Unexpected app-server method {method}");
    }
}

async Task Serve(Socket listener, CancellationToken token)
{
    while (!token.IsCancellationRequested)
    {
        using var client = await listener.AcceptAsync(token);
        connections++;
        using var stream = new NetworkStream(client);
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        string? nonce = null;
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
            if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)) nonce = line.Split(':')[1].Trim();
        Check(nonce != null, "Missing WebSocket handshake.");
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(nonce + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n"
            + $"Connection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), token);
        using var socket = WebSocket.CreateFromStream(stream, true, null, Timeout.InfiniteTimeSpan);
        var buffer = new byte[16384];
        bool initialized = false;
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var frame = await socket.ReceiveAsync(buffer.AsMemory(), token);
                if (frame.MessageType == WebSocketMessageType.Close) break;
                Check(frame.EndOfMessage && frame.MessageType == WebSocketMessageType.Text, "Expected a single app-server text frame.");
                var request = JsonNode.Parse(buffer.AsSpan(0, frame.Count))!;
                string method = (string)request["method"]!;
                if (method == "initialized") { initialized = true; continue; }
                Check(method == "initialize" || initialized, "Missing app-server initialization.");
                var reply = new { id = request["id"], result = Respond(method, request["params"]) };
                if (method == dropReply)
                {
                    dropReply = null;
                    break;
                }
                if (method == "hooks/list" && startupStarted?.TrySetResult() == true)
                    await finishStartup.Task.WaitAsync(token);
                if (method == "marketplace/upgrade" && upgradeStarted.TrySetResult())
                    await finishUpgrade.Task.WaitAsync(token);
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(reply), WebSocketMessageType.Text, true, token);
            }
        }
        catch (WebSocketException error) when (error.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely) { }
    }
}

static string PluginDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(Path.GetDirectoryName(path))!;
static object Approve(JsonNode review) => new { action = "approve", review_id = review["review_id"]!.GetValue<string>() };
static JsonNode ReadJson(string path) => JsonNode.Parse(File.ReadAllText(path))!;
static string Hash(char digit) => "sha256:" + new string(digit, 64);
static string Target(string root, string file)
{
    string path = Path.GetFullPath(file, root);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    return path;
}
static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
enum Update { None, Reject, Send }
delegate Task<JsonNode> Call(object arguments, string status, bool write = false, Update update = Update.None);
