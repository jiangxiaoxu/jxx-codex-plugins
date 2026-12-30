using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ThreadTree;

internal static class Program
{
    private const string DiscoveryVersion = "2026-07-28";
    internal static readonly JsonWriterOptions Wire = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int Main()
    {
        try
        {
            var home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrWhiteSpace(home))
                home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            // Release Windows' working-directory handle on the installed plugin version.
            home = Directory.CreateDirectory(home).FullName;
            Directory.SetCurrentDirectory(home);
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());

            using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            using var output = Console.OpenStandardOutput();
            var panel = new Panel(home);
            bool modern = false;
            while (input.ReadLine() is string line)
            {
                panel.ExpireTransfers();
                var reply = Respond(line, panel, ref modern);
                if (reply is null) continue;
                using var writer = new Utf8JsonWriter(output, Wire);
                reply.WriteTo(writer);
                writer.Flush();
                output.WriteByte((byte)'\n');
                output.Flush();
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"thread-tree: {error.Message}");
            return 1;
        }
    }

    private static JsonObject? Respond(string line, Panel panel, ref bool modern)
    {
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null };
        JsonObject Error(int code, string message)
        {
            reply["error"] = new JsonObject { ["code"] = code, ["message"] = message };
            return reply;
        }

        try
        {
            var request = JsonElement.Parse(line);
            if (String(request, "jsonrpc") != "2.0" || String(request, "method") is not string method)
                return Error(-32600, "Invalid request.");
            if (!request.TryGetProperty("id", out var id))
                return null;
            if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
                return Error(-32600, "Invalid request ID.");
            reply["id"] = id.ValueKind == JsonValueKind.String
                ? JsonValue.Create(id.GetString())
                : JsonNode.Parse(id.GetRawText());
            if (request.TryGetProperty("params", out var args) && args.ValueKind != JsonValueKind.Object)
                return Error(-32602, "Expected a parameter object.");

            JsonObject result;
            switch (method)
            {
                case "server/discover":
                    modern = true;
                    result = new JsonObject
                    {
                        ["supportedVersions"] = new JsonArray(DiscoveryVersion),
                        ["capabilities"] = Capabilities(),
                        ["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = ServerInfo() },
                    };
                    break;
                case "initialize":
                    modern = false;
                    var version = String(args, "protocolVersion");
                    result = new JsonObject
                    {
                        ["protocolVersion"] = version is "2024-11-05" or "2025-03-26" or "2025-06-18"
                            or "2025-11-25" or DiscoveryVersion ? version : "2025-11-25",
                        ["capabilities"] = Capabilities(),
                        ["serverInfo"] = ServerInfo(),
                    };
                    break;
                case "ping":
                    result = new JsonObject();
                    break;
                case "tools/list":
                    result = new JsonObject { ["tools"] = Panel.Tools() };
                    break;
                case "tools/call":
                    if (String(args, "name") is not string name || panel.Call(name, args) is not JsonObject toolResult)
                        return Error(-32602, "Unknown tool or invalid arguments.");
                    result = toolResult;
                    break;
                case "resources/list":
                    result = new JsonObject { ["resources"] = new JsonArray(Panel.Resource()) };
                    break;
                case "resources/templates/list":
                    result = new JsonObject { ["resourceTemplates"] = new JsonArray() };
                    break;
                case "resources/read":
                    if (String(args, "uri") != Panel.ResourceUri)
                        return Error(-32602, "Unknown resource.");
                    result = new JsonObject { ["contents"] = new JsonArray(Panel.Resource(includeText: true)) };
                    break;
                default:
                    return Error(-32601, "Method not found.");
            }

            if (modern)
            {
                result["resultType"] = "complete";
                if (method is "server/discover" or "tools/list" or "resources/list" or
                    "resources/templates/list" or "resources/read")
                {
                    result["ttlMs"] = 0;
                    result["cacheScope"] = "private";
                }
            }
            reply["result"] = result;
            return reply;
        }
        catch (JsonException) { return Error(-32700, "Parse error."); }
        catch (InvalidOperationException) { return Error(-32602, "Invalid parameter text."); }
    }

    private static string? String(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static JsonObject Capabilities() => new() { ["tools"] = new JsonObject(), ["resources"] = new JsonObject() };
    private static JsonObject ServerInfo() => new() { ["name"] = "thread-tree", ["version"] = Panel.Version };
}
