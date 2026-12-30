using System.Text.Json;
using System.Text.Json.Nodes;

namespace ThreadTree;

internal sealed partial class Panel(string home)
{
    public const string ResourceUri = "ui://thread-tree/panel";
    private const string Title = "Thread Tree";
    private const string OpenTool = "open_thread_tree";
    private const string SnapshotTool = "thread_tree_snapshot";
    private const string ActivityTool = "thread_tree_activity";
    public static readonly string Version = JsonElement.Parse(Text("plugin.json")).GetProperty("version").GetString()!;

    private static Stream Asset(string name) => typeof(Panel).Assembly.GetManifestResourceStream(name)
        ?? throw new IOException($"Missing embedded asset {name}.");

    private static string Text(string name)
    {
        using var reader = new StreamReader(Asset(name));
        return reader.ReadToEnd();
    }

    public static JsonObject Resource(bool includeText = false)
    {
        var resource = new JsonObject
        {
            ["uri"] = ResourceUri,
            ["name"] = Title,
            ["mimeType"] = "text/html;profile=mcp-app",
            ["_meta"] = new JsonObject
            {
                ["ui"] = new JsonObject { ["permissions"] = new JsonObject { ["clipboardWrite"] = new JsonObject() } },
            },
        };
        if (includeText)
            resource["text"] = Text("index.html")
                .Replace("<!--VERSION-->", Version)
                .Replace("<!--STYLE-->", $"<style>{Text("style.css")}\n{Text("board.css")}\n{Text("relations.css")}\n{Text("timeline.css")}</style>")
                .Replace("<!--SCRIPT-->", $"<script>{Text("filters.js")}\n{Text("relations.js")}\n{Text("board.js")}\n{Text("timeline.js")}\n{Text("app.js")}</script>");
        return resource;
    }

    public static JsonArray Tools()
    {
        var open = Tool(OpenTool, Title, "Browse unarchived threads, their subagents and board discussions.");
        open["_meta"]!["ui"]!["resourceUri"] = ResourceUri;
        open["_meta"]!["openai/ui"] = new JsonObject
        {
            ["entrypoints"] = new JsonArray(new JsonObject { ["type"] = "global" }),
        };
        using var icon = Asset("sidebar.png");
        var bytes = new byte[icon.Length];
        icon.ReadExactly(bytes);
        open["icons"] = new JsonArray(new JsonObject
        {
            ["src"] = "data:image/png;base64," + Convert.ToBase64String(bytes),
            ["mimeType"] = "image/png", ["sizes"] = new JsonArray("64x64"),
        });

        var snapshot = Tool(SnapshotTool, "Read a snapshot", "Read the current thread tree and board discussions.");
        snapshot["inputSchema"]!["properties"]!["continuation"] = new JsonObject
        {
            ["type"] = "string", ["minLength"] = 1,
        };
        var activity = Tool(ActivityTool, "Read board activity",
            "Read recorded subscription changes, notification deliveries and Board retrievals for selected agents through the snapshot time.");
        JsonObject Id() => new() { ["type"] = "string", ["format"] = "uuid" };
        activity["inputSchema"]!["properties"] = new JsonObject
        {
            ["rootId"] = Id(),
            ["agentIds"] = new JsonObject
            {
                ["type"] = "array", ["items"] = Id(), ["minItems"] = 1, ["maxItems"] = 16, ["uniqueItems"] = true,
            },
            ["through"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 253402300799999L },
        };
        activity["inputSchema"]!["required"] = new JsonArray("rootId", "agentIds", "through");
        return new JsonArray(open, snapshot, activity);
    }

    private static JsonObject Tool(string name, string title, string description) => new()
    {
        ["name"] = name, ["title"] = title, ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object", ["properties"] = new JsonObject(), ["additionalProperties"] = false,
        },
        ["annotations"] = new JsonObject
        {
            ["readOnlyHint"] = true, ["destructiveHint"] = false, ["openWorldHint"] = false,
        },
        ["_meta"] = new JsonObject { ["ui"] = new JsonObject { ["visibility"] = new JsonArray("app") } },
    };

    public JsonObject? Call(string name, JsonElement request)
    {
        if (request.TryGetProperty("arguments", out var args) && args.ValueKind != JsonValueKind.Object)
            return null;
        int count = args.ValueKind == JsonValueKind.Object ? args.GetPropertyCount() : 0;
        try
        {
            if (name == ActivityTool)
            {
                if (count != 3 || !args.TryGetProperty("rootId", out var rootId) || Id(rootId) is not string root ||
                    !args.TryGetProperty("agentIds", out var ids) || ids.ValueKind != JsonValueKind.Array ||
                    ids.GetArrayLength() is < 1 or > 16 ||
                    !args.TryGetProperty("through", out var cutoff) || cutoff.ValueKind != JsonValueKind.Number ||
                    !cutoff.TryGetInt64(out long through) || through is < 0 or > 253402300799999L)
                    return null;
                List<string> agents = [];
                foreach (var value in ids.EnumerateArray())
                {
                    if (Id(value) is not string id || agents.Contains(id)) return null;
                    agents.Add(id);
                }
                var activity = ThreadIndex.ReadActivity(home, root, agents, through);
                return StartSnapshot(activity);
            }
            if (name == OpenTool && count == 0) return Message(Title);
            if (name != SnapshotTool) return null;
            if (count == 0) return StartSnapshot(ThreadIndex.Read(home));
            if (count == 1 && args.TryGetProperty("continuation", out var token) &&
                token.ValueKind == JsonValueKind.String && token.GetString() is { Length: > 0 } key)
                return ContinueSnapshot(key);
            return null;
        }
        catch (InvalidOperationException error)
        {
            return Message(error.Message, isError: true);
        }
    }

    private static string? Id(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out var id)
            ? id.ToString("D") : null;

    private static JsonObject Message(string text, JsonObject? data = null, bool isError = false)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        };
        if (data is not null) result["structuredContent"] = data;
        if (isError) result["isError"] = true;
        return result;
    }
}
