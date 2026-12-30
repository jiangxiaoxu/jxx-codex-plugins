using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ThreadMemoryHook;

namespace ThreadMemoryPanel;

internal static class Program
{
    private const string DiscoveryVersion = "2026-07-28";
    private const string ResourceUri = "ui://thread-memory/notes";
    private static readonly string PluginDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    private static readonly string Assets = Path.Combine(PluginDirectory, "panel", "assets");
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonElement EmptyObject = JsonElement.Parse("{}"u8);
    private static readonly JsonObject ThreadId = new() { ["type"] = "string", ["format"] = "uuid" };
    private static readonly JsonObject NoteId = new() { ["type"] = "string" };

    private static readonly Tool[] Tools =
    [
        new("handoff_manager", "Thread Memory", "Browse current notes by main thread.", new(), []),
        new("handoff_hook", "Manage Thread Memory usage reports",
            "Check the current usage hook or approve the reviewed version.",
            new()
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("check", "approve") },
                ["review_id"] = new JsonObject { ["type"] = "string" },
            }, ["action"]),
        new("handoff_update", "Update the JXX plugin marketplace",
            "Refresh the configured jxx-codex-plugins marketplace and its installed plugins.", new(), []),
        new("handoff_list", "List main threads with notes",
            "List main threads with their own notes or saved subagent notes.", Paging(new()
            {
                ["selected_thread_id"] = ThreadId.DeepClone(),
                ["archive_status"] = new JsonObject
                {
                    ["type"] = "string", ["enum"] = new JsonArray("all", "active", "archived"), ["default"] = "all",
                },
                ["sort_by"] = new JsonObject
                {
                    ["type"] = "string", ["enum"] = new JsonArray("note_updated", "thread_updated"),
                    ["default"] = "note_updated",
                },
            }), []),
        new("handoff_children", "List subagents with notes", "List spawned descendants with saved main or topic notes under a main thread.",
            Paging(new()
            {
                ["thread_id"] = ThreadId.DeepClone(),
                ["include_inherited"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
            }), ["thread_id"]),
        new("handoff_topics", "List topic notes", "List a main thread or subagent's topic note IDs and descriptions, optionally as of a fork.",
            new() { ["thread_id"] = ThreadId.DeepClone(), ["from_fork"] = ThreadId.DeepClone() }, ["thread_id"]),
        new("handoff_read", "Read thread note", "Read a main or topic note, optionally as of a fork for an inherited subagent.",
            new()
            {
                ["thread_id"] = ThreadId.DeepClone(), ["from_fork"] = ThreadId.DeepClone(), ["note_id"] = NoteId.DeepClone(),
            }, ["thread_id"]),
        new("handoff_cleanup", "Clean up deleted thread data",
            "Preview deleted local threads and permanently clear their notes, revisions, and search entries on confirmation.",
            new() { ["thread_ids"] = new JsonObject { ["type"] = "array", ["items"] = ThreadId } }, []),
    ];

    private static JsonObject Paging(JsonObject properties)
    {
        properties["query"] = new JsonObject { ["type"] = "string", ["maxLength"] = 256 };
        properties["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 100, ["default"] = 30 };
        properties["page"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = int.MaxValue, ["default"] = 1 };
        return properties;
    }

    public static int Main()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

        // Windows blocks cache directory moves while the panel uses the plugin version as its working directory.
        home = Directory.CreateDirectory(home).FullName;
        Directory.SetCurrentDirectory(home);

        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        using var input = new BufferedStream(Console.OpenStandardInput());
        using var output = Console.OpenStandardOutput();
        var line = new ArrayBufferWriter<byte>();
        var outputLock = new Lock();
        Task operations = Task.CompletedTask;
        Task? startup = null;
        Task? firstCatalog = null;
        bool negotiated = false, modern = false;

        void Write(JsonObject reply, bool discoveryProtocol)
        {
            if (discoveryProtocol && reply["result"] is JsonObject result)
            {
                result["resultType"] = "complete";
                if (result.ContainsKey("supportedVersions") || result.ContainsKey("tools") ||
                    result.ContainsKey("resources") || result.ContainsKey("resourceTemplates") || result.ContainsKey("contents"))
                {
                    result["ttlMs"] = 0;
                    result["cacheScope"] = "private";
                }
            }
            lock (outputLock)
            {
                using var writer = new Utf8JsonWriter(output);
                reply.WriteTo(writer);
                writer.Flush();
                output.WriteByte((byte)'\n');
                output.Flush();
            }
        }

        // Desktop can release a short-lived discovery connection as soon as it
        // receives the catalog. Give the check a bounded window without stalling
        // the input loop, pings or note requests.
        async Task WriteCatalog(Task check, JsonObject reply, bool discoveryProtocol)
        {
            await Task.WhenAny(check, Task.Delay(TimeSpan.FromSeconds(2)));
            Write(reply, discoveryProtocol);
        }

        // Preserve the order of approval and update actions, but don't make a note
        // read or a ping wait for a marketplace download. RPC replies carry their IDs.
        void QueueOperation(JsonObject reply, JsonElement args)
        {
            var request = args.Clone();
            bool discoveryProtocol = modern;
            operations = operations.ContinueWith(prior =>
            {
                prior.GetAwaiter().GetResult();
                try
                {
                    reply["result"] = CallTool(home, request);
                }
                catch (InvalidOperationException)
                {
                    RpcError(reply, -32602, "Invalid parameter text.");
                }
                Write(reply, discoveryProtocol);
            }, TaskScheduler.Default);
        }

        try
        {
            int value;
            do
            {
                value = input.ReadByte();
                if (value is -1 or '\n')
                {
                    if (value == '\n' || line.WrittenCount != 0)
                    {
                        var reply = Respond(home, line.WrittenMemory, QueueOperation, out var method);
                        bool discovered = method == "server/discover" && reply?["result"] is not null;
                        if (discovered)
                            modern = true;
                        else if (method == "initialize" && reply?["result"] is not null)
                            negotiated = true;
                        // Shared connections complete discovery without a legacy initialized
                        // notification. Additional chats can request the same catalog again.
                        if (discovered || (negotiated && method == "notifications/initialized" && reply is null))
                            startup ??= Task.Run(() => PanelHooks.CheckOnStartup(home, PluginDirectory));
                        if (reply is not null)
                        {
                            if (method == "tools/list" && firstCatalog is null && startup is { IsCompleted: false })
                                firstCatalog = WriteCatalog(startup, reply, modern);
                            else
                                Write(reply, modern);
                        }
                    }
                    line.Clear();
                }
                else
                {
                    line.GetSpan(1)[0] = (byte)value;
                    line.Advance(1);
                }
            } while (value != -1);
            Task.WhenAll(operations, startup ?? Task.CompletedTask, firstCatalog ?? Task.CompletedTask)
                .GetAwaiter().GetResult();
            return 0;
        }
        catch (IOException)
        {
            return 1;
        }
    }

    private static JsonObject? Respond(string home, ReadOnlyMemory<byte> raw,
        Action<JsonObject, JsonElement> queueOperation, out string? method)
    {
        method = null;
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null };
        JsonDocument document;
        try
        {
            if (raw.Span.StartsWith(Encoding.UTF8.Preamble))
                raw = raw[Encoding.UTF8.Preamble.Length..];
            Utf8.GetCharCount(raw.Span);
            document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 1000 });
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            return RpcError(reply, -32700, "Parse error.");
        }

        using (document)
        {
            var request = document.RootElement;
            try
            {
                if (request.ValueKind != JsonValueKind.Object || String(request, "jsonrpc") != "2.0" ||
                    (method = String(request, "method")) is null)
                    return RpcError(reply, -32600, "Invalid request.");
                if (!request.TryGetProperty("id", out var id))
                    return null;
                if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
                    return RpcError(reply, -32600, "Invalid request.");
                if (id.ValueKind != JsonValueKind.Null)
                    reply["id"] = id.ValueKind == JsonValueKind.String ? JsonValue.Create(id.GetString()) :
                        JsonNode.Parse(id.GetRawText());
                var args = request.TryGetProperty("params", out var supplied) ? supplied : EmptyObject;
                if (args.ValueKind != JsonValueKind.Object)
                    return RpcError(reply, -32602, "Expected a parameter object.");
                if (method == "tools/call" && String(args, "name") is "handoff_hook" or "handoff_update")
                {
                    queueOperation(reply, args);
                    return null;
                }

                var result = method switch
                {
                    "server/discover" => new JsonObject
                    {
                        ["supportedVersions"] = new JsonArray(DiscoveryVersion),
                        ["capabilities"] = Capabilities(),
                        ["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = ServerInfo() },
                    },
                    "initialize" => Initialize(args),
                    "ping" => new JsonObject(),
                    "tools/list" => new JsonObject { ["tools"] = ToolDescriptors() },
                    "tools/call" => CallTool(home, args),
                    "resources/list" => new JsonObject { ["resources"] = new JsonArray(Resource()) },
                    "resources/templates/list" => new JsonObject { ["resourceTemplates"] = new JsonArray() },
                    "resources/read" => ReadResource(args),
                    _ => null,
                };
                if (result is null)
                    return RpcError(reply, -32601, "Method not found.");
                reply["result"] = result;
                return reply;
            }
            catch (InvalidOperationException)
            {
                return RpcError(reply, -32602, "Invalid parameter text.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                return RpcError(reply, -32603, "The panel resource could not be read.");
            }
            catch (ArgumentException error)
            {
                return RpcError(reply, -32602, error.Message);
            }
        }
    }

    private static JsonObject RpcError(JsonObject reply, int code, string message)
    {
        reply["error"] = new JsonObject { ["code"] = code, ["message"] = MediaText.OmitDataUrls(message) };
        return reply;
    }

    private static JsonObject Capabilities() => new() { ["tools"] = new JsonObject(), ["resources"] = new JsonObject() };
    private static JsonObject ServerInfo() => new() { ["name"] = "thread-memory", ["version"] = "1" };

    private static JsonObject Initialize(JsonElement args)
    {
        var version = String(args, "protocolVersion");
        return new JsonObject
        {
            ["protocolVersion"] = version is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25" or DiscoveryVersion
                ? version : "2025-11-25",
            ["capabilities"] = Capabilities(),
            ["serverInfo"] = ServerInfo(),
        };
    }

    private static JsonObject Resource() => new()
    {
        ["uri"] = ResourceUri,
        ["name"] = "Thread Memory",
        ["mimeType"] = "text/html;profile=mcp-app",
        ["_meta"] = new JsonObject
        {
            ["ui"] = new JsonObject { ["permissions"] = new JsonObject { ["clipboardWrite"] = new JsonObject() } },
        },
    };

    private static JsonObject ReadResource(JsonElement args)
    {
        if (String(args, "uri") != ResourceUri)
            throw new ArgumentException("Unknown UI resource.");
        var resource = Resource();
        resource["text"] = File.ReadAllText(Path.Combine(Assets, "handoffs.html"), Utf8);
        return new JsonObject { ["contents"] = new JsonArray(resource) };
    }

    private static JsonArray ToolDescriptors()
    {
        var descriptors = new JsonArray();
        foreach (var tool in Tools)
        {
            var ui = new JsonObject { ["visibility"] = new JsonArray("app") };
            var meta = new JsonObject { ["ui"] = ui };
            var destructive = tool.Name is "handoff_cleanup" or "handoff_hook" or "handoff_update";
            var descriptor = new JsonObject
            {
                ["name"] = tool.Name,
                ["title"] = tool.Title,
                ["description"] = tool.Description,
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = tool.Properties.DeepClone(),
                    ["required"] = new JsonArray(tool.Required.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
                    ["additionalProperties"] = false,
                },
                ["annotations"] = new JsonObject
                {
                    ["readOnlyHint"] = !destructive, ["destructiveHint"] = destructive,
                    ["idempotentHint"] = tool.Name == "handoff_cleanup", ["openWorldHint"] = tool.Name == "handoff_update",
                },
                ["_meta"] = meta,
            };
            if (tool.Name == "handoff_manager")
            {
                ui["resourceUri"] = ResourceUri;
                meta["openai/ui"] = new JsonObject
                {
                    ["entrypoints"] = new JsonArray(new JsonObject { ["type"] = "global" }),
                };
                try
                {
                    var icon = File.ReadAllBytes(Path.Combine(Assets, "thread-memory-entrypoint.png"));
                    descriptor["icons"] = new JsonArray(new JsonObject
                    {
                        ["src"] = $"data:image/png;base64,{Convert.ToBase64String(icon)}",
                        ["mimeType"] = "image/png",
                        ["sizes"] = new JsonArray("64x64"),
                    });
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Codex can still open the app with its fallback icon.
                }
            }
            descriptors.Add((JsonNode)descriptor);
        }
        return descriptors;
    }

    private static JsonObject CallTool(string home, JsonElement request)
    {
        var name = String(request, "name");
        var tool = Array.Find(Tools, item => item.Name == name);
        if (tool is null)
            return ToolError("Unknown handoff tool.");
        var args = request.TryGetProperty("arguments", out var supplied) ? supplied : EmptyObject;
        if (args.ValueKind != JsonValueKind.Object ||
            args.EnumerateObject().Any(property => !tool.Properties.ContainsKey(property.Name)) ||
            tool.Required.Any(required => !args.TryGetProperty(required, out _)))
            return ToolError("Invalid handoff tool arguments.");

        try
        {
            var result = name switch
            {
                "handoff_list" => PanelThreads.List(home, args),
                "handoff_children" => PanelThreads.ListChildren(home, args),
                "handoff_topics" => PanelNotes.ListTopics(home, args),
                "handoff_read" => PanelThreads.Read(home, args),
                "handoff_cleanup" => PanelCleanup.Run(home, args),
                "handoff_hook" => PanelHooks.Run(home, PluginDirectory, args),
                "handoff_update" => PanelUpdates.Run(home, PluginDirectory),
                _ => new JsonObject(),
            };
            return new JsonObject { ["content"] = new JsonArray(), ["structuredContent"] = result };
        }
        catch (TopicNotes.TopicException error)
        {
            return ToolError(error.Message, error.Code);
        }
        catch (ThreadMemory.InheritanceUnavailable error)
        {
            return ToolError(error.Message, "inheritance_unavailable");
        }
        catch (ThreadMemory.InvalidNoteRollout error)
        {
            return ToolError(error.Message, "invalid_rollout");
        }
        catch (FileNotFoundException)
        {
            return ToolError("A verified local rollout is required to access this note.", "rollout_unavailable");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or JsonException
                                      or DecoderFallbackException)
        {
            return ToolError("The local thread data could not be read or updated.");
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        {
            return ToolError(error.Message);
        }
    }

    private static JsonObject ToolError(string message, string code = "panel_error")
    {
        string text = MediaText.OmitDataUrls(message);
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["structuredContent"] = new JsonObject { ["code"] = code, ["message"] = text },
            ["isError"] = true,
        };
    }

    private static string? String(JsonElement value, string name) =>
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private sealed record Tool(string Name, string Title, string Description, JsonObject Properties, string[] Required);
}
