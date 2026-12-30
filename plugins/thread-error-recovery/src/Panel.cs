using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ThreadErrorRecovery;

internal static class Panel
{
    private const string Uri = "ui://thread-error-recovery/panel";
    private const string Title = "Thread Error Recovery";

    public static async Task<int> RunAsync(string home, string version)
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = Console.OpenStandardOutput();
        var gate = new Lock();
        Task operations = Task.CompletedTask;
        var statistics = new Statistics(home);
        Task? startup = null, catalog = null;
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool negotiated = false, modern = false;

        void Write(JsonObject reply)
        {
            if (modern && reply["result"] is JsonObject result)
            {
                result["resultType"] = "complete";
                if (result.ContainsKey("supportedVersions") || result.ContainsKey("tools") ||
                    result.ContainsKey("resources") || result.ContainsKey("resourceTemplates") || result.ContainsKey("contents"))
                {
                    result["ttlMs"] = 0;
                    result["cacheScope"] = "private";
                }
            }
            lock (gate)
            {
                using var writer = new Utf8JsonWriter(output);
                reply.WriteTo(writer);
                writer.Flush();
                output.WriteByte((byte)'\n');
                output.Flush();
            }
        }

        void Ensure()
        {
            if (startup is not null) return;
            Queue("ensure", null);
            startup = operations;
        }

        // Serialize controls with startup, without tying up MCP discovery or pings.
        void Queue(string action, JsonObject? reply)
        {
            var prior = operations;
            operations = Task.Run(async () =>
            {
                await prior;
                try
                {
                    var state = await Service.RequestAsync(home, version, action is "resetStats" or "backfill" ? "status" : action, reply is null ? launched : null);
                    if (reply is null) return;
                    statistics.Populate(state, action);
                    reply["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(), ["structuredContent"] = state,
                    };
                }
                catch (Exception error)
                {
                    if (reply is null)
                    {
                        Console.Error.WriteLine(error.Message);
                        return;
                    }
                    Error(reply, -32603, error.Message);
                }
                Write(reply);
            });
        }

        // Short-lived Desktop discovery clients can terminate the process immediately
        // after reading the catalog. Wait for process creation, never for a socket
        // handshake. A competing host already starting the worker owns its launch.
        async Task FirstCatalog(JsonObject reply)
        {
            await Task.WhenAny(launched.Task, Task.Delay(TimeSpan.FromSeconds(11)));
            Write(reply);
        }

        void Handle(string line)
        {
            var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null };
            JsonElement request;
            try { request = JsonElement.Parse(line); }
            catch (JsonException)
            {
                Write(Error(reply, -32700, "Parse error."));
                return;
            }
            if (String(request, "jsonrpc") != "2.0" || String(request, "method") is not string method)
            {
                Write(Error(reply, -32600, "Invalid request."));
                return;
            }
            if (!request.TryGetProperty("id", out var id))
            {
                if (method == "notifications/initialized" && negotiated) Ensure();
                return;
            }
            if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
            {
                Write(Error(reply, -32600, "Invalid request id."));
                return;
            }
            reply["id"] = JsonNode.Parse(id.GetRawText());
            if (request.TryGetProperty("params", out var args) && args.ValueKind != JsonValueKind.Object)
            {
                Write(Error(reply, -32602, "Expected a parameter object."));
                return;
            }
            switch (method)
            {
                case "server/discover":
                    modern = true;
                    Ensure();
                    reply["result"] = new JsonObject
                    {
                        ["supportedVersions"] = new JsonArray("2026-07-28"),
                        ["capabilities"] = Capabilities(),
                        ["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = ServerInfo(version) },
                    };
                    break;
                case "initialize":
                    reply["result"] = Initialize(String(args, "protocolVersion"), version);
                    negotiated = true;
                    break;
                case "ping":
                    reply["result"] = new JsonObject();
                    break;
                case "tools/list":
                    reply["result"] = new JsonObject { ["tools"] = Tools() };
                    if (catalog is not null && startup is { IsCompleted: true } &&
                        File.Exists(Path.Combine(home, "app-server-control", "app-server-control.sock")))
                    {
                        // A new chat may reuse a shared MCP connection after the
                        // listener exited. Recheck asynchronously without delaying it.
                        startup = null;
                        Ensure();
                    }
                    if (catalog is null && startup is not null)
                    {
                        catalog = FirstCatalog(reply);
                        return;
                    }
                    break;
                case "tools/call":
                    if (Action(args) is string action)
                    {
                        Queue(action, reply);
                        return;
                    }
                    Error(reply, -32602, "Unknown tool or invalid arguments.");
                    break;
                case "resources/list":
                    reply["result"] = new JsonObject { ["resources"] = new JsonArray(Resource()) };
                    break;
                case "resources/templates/list":
                    reply["result"] = new JsonObject { ["resourceTemplates"] = new JsonArray() };
                    break;
                case "resources/read":
                    if (String(args, "uri") != Uri)
                        Error(reply, -32602, "Unknown resource.");
                    else
                    {
                        using var reader = new StreamReader(Asset("panel.html"));
                        var resource = Resource();
                        resource["text"] = reader.ReadToEnd();
                        reply["result"] = new JsonObject { ["contents"] = new JsonArray(resource) };
                    }
                    break;
                default:
                    Error(reply, -32601, "Method not found.");
                    break;
            }
            Write(reply);
        }

        try
        {
            while (input.ReadLine() is string line)
            {
                try { Handle(line); }
                catch (InvalidOperationException)
                {
                    Write(Error(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null }, -32600, "Invalid request."));
                }
            }
            await Task.WhenAll(operations, catalog ?? Task.CompletedTask);
            await statistics.Work;
            return 0;
        }
        catch (IOException) { return 1; }
    }

    private static string? String(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Action(JsonElement args)
    {
        var name = String(args, "name");
        if (name is null) return null;
        if (!args.TryGetProperty("arguments", out var input))
            return name is "recovery_panel" or "recovery_status" ? "status" : null;
        if (input.ValueKind != JsonValueKind.Object) return null;
        if (name is "recovery_panel" or "recovery_status")
            return input.GetPropertyCount() == 0 ? "status" : null;
        if (name != "recovery_control" || input.GetPropertyCount() != 1) return null;
        var action = String(input, "action");
        return action is "start" or "stop" or "restart" or "resetStats" or "backfill" ? action : null;
    }

    private static JsonObject Error(JsonObject reply, int code, string message)
    {
        reply["error"] = new JsonObject { ["code"] = code, ["message"] = message };
        return reply;
    }

    private static JsonObject Initialize(string? protocol, string version) => new()
    {
        ["protocolVersion"] = protocol is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25" or "2026-07-28"
            ? protocol : "2025-11-25",
        ["capabilities"] = Capabilities(), ["serverInfo"] = ServerInfo(version),
    };

    private static JsonObject Capabilities() => new() { ["tools"] = new JsonObject(), ["resources"] = new JsonObject() };
    private static JsonObject ServerInfo(string version) => new() { ["name"] = "thread-error-recovery", ["version"] = version };

    private static Stream Asset(string name) => typeof(Panel).Assembly.GetManifestResourceStream(name)
        ?? throw new IOException($"Missing embedded asset {name}.");

    private static JsonObject Resource() => new()
    {
        ["name"] = Title, ["uri"] = Uri, ["mimeType"] = "text/html;profile=mcp-app",
    };

    private static JsonObject Tool(string name, string title, bool control = false)
    {
        var properties = new JsonObject();
        if (control)
            properties["action"] = new JsonObject
            {
                ["type"] = "string", ["enum"] = new JsonArray("start", "stop", "restart", "resetStats", "backfill"),
            };
        return new JsonObject
        {
            ["name"] = name, ["title"] = title,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false,
                ["required"] = control ? new JsonArray("action") : new JsonArray(),
            },
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = !control, ["destructiveHint"] = control, ["openWorldHint"] = false,
            },
            ["_meta"] = new JsonObject { ["ui"] = new JsonObject { ["visibility"] = new JsonArray("app") } },
        };
    }

    private static JsonArray Tools()
    {
        var entry = Tool("recovery_panel", Title);
        entry["_meta"]!["ui"]!["resourceUri"] = Uri;
        entry["_meta"]!["openai/ui"] = new JsonObject
        {
            ["entrypoints"] = new JsonArray(new JsonObject { ["type"] = "global" }),
        };
        using var icon = Asset("entrypoint.png");
        var bytes = new byte[icon.Length];
        icon.ReadExactly(bytes);
        entry["icons"] = new JsonArray(new JsonObject
        {
            ["src"] = "data:image/png;base64," + Convert.ToBase64String(bytes),
            ["mimeType"] = "image/png", ["sizes"] = new JsonArray("64x64"),
        });
        return new JsonArray(entry, Tool("recovery_status", "Check the recovery listener"),
            Tool("recovery_control", "Control the recovery listener, backfill history or reset statistics", control: true));
    }
}
