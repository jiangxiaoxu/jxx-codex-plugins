#:property PublishAot=false

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using ZstdSharp;

if (args.Length > 2)
{
    Console.Error.WriteLine("Usage: dotnet run --file verify-panel.cs -- [panel.exe] [cli.exe]");
    return 2;
}

string plugin = PluginDirectory();
string panel = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(plugin, "bin", "Thread-Memory-Panel.exe"));
string cli = Path.GetFullPath(args.Length > 1 ? args[1] : Path.Combine(plugin, "bin", "Thread-Memory.exe"));
using var temporary = new TemporaryDirectory();
try
{
    SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    await VerifyPanel(Path.Combine(temporary.Path, "listing"), panel, cli, plugin);
    await VerifySelectionAndIndexAvailability(Path.Combine(temporary.Path, "selection"), panel, cli);
    await VerifyRelativeSqliteHome(Path.Combine(temporary.Path, "sqlite-home"), panel);
    await VerifyTopicNotes(Path.Combine(temporary.Path, "topics"), panel, cli);
    await VerifyUnarchivedForkAfterTopicArchive(Path.Combine(temporary.Path, "unarchived-fork"), panel, cli);
    await VerifyChildDirectory(Path.Combine(temporary.Path, "children"), panel, cli);
    await VerifyForkDirectory(Path.Combine(temporary.Path, "fork-children"), panel, cli);
    await VerifySubagentTopicOwners(Path.Combine(temporary.Path, "child-topics"), panel, cli);
    await VerifyCleanup(Path.Combine(temporary.Path, "cleanup"), panel, cli);
    await VerifySearchOnlyCleanup(Path.Combine(temporary.Path, "search-only-cleanup"), panel, cli);
    Console.WriteLine("Thread Memory MCP panel checks passed.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static string PluginDirectory([CallerFilePath] string path = "") =>
    Path.GetDirectoryName(Path.GetDirectoryName(path))!;

static async Task VerifySharedHost(string home, string panel, string plugin, string protocol, JsonElement legacyTools,
    JsonElement legacyResource)
{
    // Codex consumes CODEX_MCP_PROTOCOL_VERSION and supplies metadata on each request.
    // A shared host starts with discovery, without a legacy initialize/initialized pair.
    await using var mcp = new McpClient(panel, home, workingDirectory: plugin);
    var meta = new Dictionary<string, object>
    {
        ["io.modelcontextprotocol/protocolVersion"] = protocol,
        ["io.modelcontextprotocol/clientInfo"] = new { name = "codex", version = "1" },
        ["io.modelcontextprotocol/clientCapabilities"] = new { },
    };
    async Task<JsonElement> Request(string method, object? parameters = null)
    {
        var result = await mcp.Request(method, parameters ?? new { _meta = meta });
        Check(result.GetProperty("resultType").GetString() == "complete", $"Incomplete shared MCP response to {method}.");
        if (method is not ("tools/call" or "ping"))
            Check(result.GetProperty("ttlMs").GetInt64() == 0 && result.GetProperty("cacheScope").GetString() == "private",
                $"Invalid shared MCP cache policy for {method}.");
        return result;
    }

    var discovery = await Request("server/discover");
    var info = discovery.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo");
    var capabilities = discovery.GetProperty("capabilities");
    Check(discovery.GetProperty("supportedVersions").EnumerateArray().Any(item => item.GetString() == protocol)
        && info.GetProperty("name").GetString() == "thread-memory" && !string.IsNullOrEmpty(info.GetProperty("version").GetString())
        && capabilities.GetProperty("tools").ValueKind == JsonValueKind.Object
        && capabilities.GetProperty("resources").ValueKind == JsonValueKind.Object,
        "Shared discovery must advertise the configured protocol, panel identity, tools and resources.");
    Check(JsonElement.DeepEquals((await Request("tools/list")).GetProperty("tools"), legacyTools),
        "Shared discovery changed the panel tools or sidebar metadata.");
    var uri = legacyResource.GetProperty("uri").GetString();
    var resource = (await Request("resources/list")).GetProperty("resources").EnumerateArray().Single();
    Check(resource.GetProperty("uri").GetString() == uri
        && (await Request("resources/templates/list")).GetProperty("resourceTemplates").GetArrayLength() == 0
        && JsonElement.DeepEquals((await Request("resources/read", new { _meta = meta, uri })).GetProperty("contents")[0], legacyResource),
        "Shared discovery changed the panel resource.");
    await Request("ping");
    var opened = await Request("tools/call", new { _meta = meta, name = "handoff_manager", arguments = new { } });
    Check(opened.GetProperty("structuredContent").ValueKind == JsonValueKind.Object && !opened.TryGetProperty("isError", out _),
        "The shared host could not open the panel.");
    var invalid = await Request("tools/call", new { _meta = meta, name = "handoff_hook", arguments = new { } });
    Check(invalid.GetProperty("isError").GetBoolean() && invalid.GetProperty("structuredContent").GetProperty("code").GetString() == "panel_error",
        "Queued hook argument errors must remain completed tool results.");
    Check(JsonElement.DeepEquals(await Request("server/discover"), discovery)
        && JsonElement.DeepEquals((await Request("tools/list")).GetProperty("tools"), legacyTools),
        "A second discovery on the same connection changed the panel catalog.");
    await mcp.Finish();
}

static async Task VerifyPanel(string home, string panel, string cli, string plugin)
{
    using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(plugin, ".codex-plugin", "plugin.json")));
    var root = manifest.RootElement;
    string? config = root.GetProperty("mcpServers").GetString();
    Check(config == "./.mcp.json", "The Codex compatibility manifest must point to ./.mcp.json.");
    Check(root.GetProperty("interface").GetProperty("defaultPrompt").ValueKind is JsonValueKind.Array or JsonValueKind.String,
        "The compatibility manifest must declare defaultPrompt as a string or an array.");
    using var servers = JsonDocument.Parse(File.ReadAllText(Path.Combine(plugin, config!)));
    var server = servers.RootElement.GetProperty("mcpServers").GetProperty("thread-memory");
    string? command = server.GetProperty("command").GetString();
    Check(server.GetProperty("type").GetString() == "stdio" && server.GetProperty("cwd").GetString() == "."
        && command == "./bin/Thread-Memory-Panel.exe", "The MCP server must launch the packaged panel from the plugin root.");
    var protocol = server.GetProperty("env").GetProperty("CODEX_MCP_PROTOCOL_VERSION").GetString();
    Check(protocol == "2026-07-28" && server.GetProperty("env_vars").EnumerateArray()
        .Select(item => item.GetString()).ToHashSet().SetEquals(["CODEX_HOME", "CODEX_SQLITE_HOME"]),
        "The shared MCP server must select the modern protocol and forward both Codex homes.");

    Directory.CreateDirectory(home);
    string assets = Path.Combine(plugin, "panel", "assets");
    string version = root.GetProperty("version").GetString()!;
    string stagedRoot = Path.Combine(home, "plugins", "cache", "jxx-codex-plugins", "thread-memory");
    string stagedPlugin = Path.Combine(stagedRoot, version);
    string stagedPanel = Path.GetFullPath(command!, stagedPlugin);
    Directory.CreateDirectory(Path.GetDirectoryName(stagedPanel)!);
    string stagedAssets = Directory.CreateDirectory(Path.Combine(stagedPlugin, "panel", "assets")).FullName;
    File.Copy(panel, stagedPanel);
    File.Copy(Path.Combine(assets, "handoffs.html"), Path.Combine(stagedAssets, "handoffs.html"));
    File.Copy(Path.Combine(assets, "thread-memory-entrypoint.png"), Path.Combine(stagedAssets, "thread-memory-entrypoint.png"));

    await using var mcp = new McpClient(stagedPanel, home, workingDirectory: stagedPlugin);
    var initialize = await mcp.Request("initialize", new { protocolVersion = "2025-11-25" });
    Check(initialize.GetProperty("protocolVersion").GetString() == "2025-11-25"
        && initialize.GetProperty("capabilities").TryGetProperty("tools", out _)
        && initialize.GetProperty("capabilities").TryGetProperty("resources", out _), "MCP initialization returned invalid capabilities.");
    await mcp.Notify("notifications/initialized");

    // Neither the active version nor the whole plugin root may be pinned by the running panel.
    string backup = Path.Combine(home, "backup");
    foreach (var directory in new[] { stagedPlugin, stagedRoot })
    {
        Directory.Move(directory, backup);
        Directory.Move(backup, directory);
    }

    const string uri = "ui://thread-memory/notes";
    var resource = (await mcp.Request("resources/read", new { uri })).GetProperty("contents")[0];
    string? resourceHtml = resource.GetProperty("text").GetString();
    string versionBadge = $" <span id=\"plugin-version\" class=\"meta\">v{WebUtility.HtmlEncode(version)}</span>";
    string packagedHtml = File.ReadAllText(Path.Combine(assets, "handoffs.html"));
    Check(resource.GetProperty("mimeType").GetString() == "text/html;profile=mcp-app"
        && resourceHtml?.Contains($"<h1>Thread Memory{versionBadge}</h1>", StringComparison.Ordinal) == true
        && resourceHtml == packagedHtml,
        "The first MCP resource read must serve the packaged version in the heading even without a runtime manifest.");

    var catalog = await mcp.Request("tools/list");
    Check(!initialize.TryGetProperty("resultType", out _) && !catalog.TryGetProperty("resultType", out _),
        "Legacy initialization and tool discovery must retain the legacy response format.");
    await VerifySharedHost(home, stagedPanel, stagedPlugin, protocol!, catalog.GetProperty("tools"), resource);
    var tools = catalog.GetProperty("tools").EnumerateArray().ToArray();
    string[] expected = ["handoff_children", "handoff_cleanup", "handoff_hook", "handoff_list", "handoff_manager", "handoff_read", "handoff_topics", "handoff_update"];
    Check(tools.Select(tool => tool.GetProperty("name").GetString()).Order().SequenceEqual(expected),
        "The panel advertises unexpected tools.");
    foreach (var tool in tools)
        Check(tool.GetProperty("_meta").GetProperty("ui").GetProperty("visibility").EnumerateArray()
            .Select(value => value.GetString()).SequenceEqual(["app"]), "Panel tools must be app-only.");
    Check(Annotations("handoff_topics").GetProperty("readOnlyHint").GetBoolean()
        && Annotations("handoff_read").GetProperty("readOnlyHint").GetBoolean()
        && Annotations("handoff_cleanup").GetProperty("destructiveHint").GetBoolean(),
        "Note browsing and deleted-thread cleanup must advertise their effects.");
    Check(!Annotations("handoff_hook").GetProperty("readOnlyHint").GetBoolean()
        && Annotations("handoff_update").GetProperty("openWorldHint").GetBoolean(),
        "The panel must disclose approval changes and marketplace access.");
    var topicsSchema = tools.Single(tool => tool.GetProperty("name").GetString() == "handoff_topics").GetProperty("inputSchema");
    Check(topicsSchema.GetProperty("properties").GetProperty("from_fork").GetProperty("format").GetString() == "uuid"
        && topicsSchema.GetProperty("required").EnumerateArray().Select(value => value.GetString()).SequenceEqual(["thread_id"]),
        "The topic directory must advertise an optional fork scope.");

    var entrypoint = tools.Single(tool => tool.GetProperty("name").GetString() == "handoff_manager");
    var metadata = entrypoint.GetProperty("_meta");
    Check(metadata.GetProperty("ui").GetProperty("resourceUri").GetString() == uri
        && metadata.GetProperty("openai/ui").GetProperty("entrypoints")[0].GetProperty("type").GetString() == "global",
        "The panel does not advertise a global sidebar entrypoint.");
    var icon = entrypoint.GetProperty("icons")[0];
    const string dataPrefix = "data:image/png;base64,";
    string iconSource = icon.GetProperty("src").GetString()!;
    Check(iconSource.StartsWith(dataPrefix, StringComparison.Ordinal) && icon.GetProperty("mimeType").GetString() == "image/png"
        && Convert.FromBase64String(iconSource[dataPrefix.Length..]).SequenceEqual(File.ReadAllBytes(Path.Combine(
            assets, "thread-memory-entrypoint.png"))), "The sidebar icon has incorrect bytes or MIME type.");
    await mcp.Tool("handoff_manager");

    string active = NewId(), archived = NewId(), fallback = NewId(), spawned = NewId();
    string database = CreateThreadIndex(home);
    AddThread(database, active, "Needle 活跃", "Résumé from Codex", archived: false, updatedMs: 1_799_020_800_123);
    AddThread(database, archived, "Needle archived", "Preview data:image/png;base64,cGFuZWwtcHJldmlldy1zZWNyZXQ= ended",
        archived: true, updatedMs: 1_767_225_600_000);
    AddThread(database, spawned, "Needle child", null, archived: false, updatedMs: 1_799_020_800_124);
    Execute(database, "INSERT INTO thread_spawn_edges VALUES ($parent, $child, 'closed')", ("$parent", active), ("$child", spawned));
    var missingStore = await mcp.Tool("handoff_list", new { selected_thread_id = active });
    var missingChildStore = await mcp.Tool("handoff_children", new { thread_id = active });
    var unreadableNote = await mcp.Tool("handoff_read", new { thread_id = spawned });
    Check(!missingStore.GetProperty("note_store_available").GetBoolean()
        && !missingChildStore.GetProperty("note_store_available").GetBoolean()
        && missingStore.GetProperty("selected_available").GetBoolean()
        && unreadableNote.GetProperty("note_available").ValueKind == JsonValueKind.Null,
        "A verified main thread remains selectable before its note store is created.");

    string fallbackPath = WriteRollout(home, fallback, archived: true);
    await SaveNote(cli, home, fallback, "Archived note without an index row");
    using (var compressor = new Compressor())
        File.WriteAllBytes(fallbackPath + ".zst", compressor.Wrap(File.ReadAllBytes(fallbackPath)).ToArray());
    File.Delete(fallbackPath);
    WriteRollout(home, active);
    string markdown = """
        # Goal 🎯
        ## Current progress

        > 保留笔记

        - Checklist
          1. [x] Render note
          2. [ ] Read note

        Use `look <up>`.

        ```text
        <raw>
        ```

        <script>alert(1)</script>

        [Local file](E:/Project/note.md)
        <https://example.invalid/autolink>
        ![Remote image](https://example.invalid/tracker.png)
        """.ReplaceLineEndings("\n");
    await SaveNote(cli, home, active, markdown);
    string activeUpdatedAt = NoteUpdatedAt(home, active);
    WriteRollout(home, spawned);
    await SaveNote(cli, home, spawned, "Shown under its main thread");
    WriteRollout(home, archived, archived: true);
    await SaveNote(cli, home, archived, "Archived note");

    var first = await mcp.Tool("handoff_list", new { limit = 2 });
    Check(first.GetProperty("total").GetInt32() == 3 && first.GetProperty("total_pages").GetInt32() == 2
        && first.GetProperty("page").GetInt32() == 1 && ThreadIds(first).SequenceEqual([archived, active]),
        "The directory must filter auxiliary threads before sorting and paging.");
    var last = await mcp.Tool("handoff_list", new { limit = 2, page = 2 });
    Check(ThreadIds(last).SequenceEqual([fallback]) && last.GetProperty("page").GetInt32() == 2
        && last.GetProperty("items")[0].GetProperty("archived").GetBoolean(),
        "The final page must include the archived main thread verified by its compressed rollout header.");

    var byThread = await mcp.Tool("handoff_list", new { query = "  NEEDLE  ", sort_by = "thread_updated" });
    var firstItem = byThread.GetProperty("items")[0];
    Check(ThreadIds(byThread).SequenceEqual([active, archived])
        && firstItem.GetProperty("title").GetString() == "Needle 活跃"
        && firstItem.GetProperty("preview").GetString() == "Résumé from Codex"
        && firstItem.GetProperty("thread_updated_at").GetString() == "2027-01-04T00:00:00.123Z",
        "The panel must search titles and order matches by Codex activity when requested.");
    Check(byThread.GetProperty("items")[1].GetProperty("preview").GetString() == "Preview [data URL omitted] ended"
        && !byThread.GetProperty("items").EnumerateArray().Any(item => item.TryGetProperty("summary", out _)
            || item.TryGetProperty("markdown", out _) || item.TryGetProperty("body", out _) || item.TryGetProperty("summary_html", out _)),
        "The directory must omit Base64 previews and saved note bodies.");
    var archivedOnly = await mcp.Tool("handoff_list", new { query = "Needle", archive_status = "archived" });
    var activeOnly = await mcp.Tool("handoff_list", new { archive_status = "active", limit = 2, page = int.MaxValue });
    Check(ThreadIds(archivedOnly).SequenceEqual([archived]) && ThreadIds(activeOnly).SequenceEqual([active])
        && activeOnly.GetProperty("page").GetInt32() == 1 && activeOnly.GetProperty("total_pages").GetInt32() == 1,
        "The panel did not apply the archive filter before counting and paging.");
    var empty = await mcp.Tool("handoff_list", new { query = "No matching thread", limit = 2, page = 2 });
    Check(!ThreadIds(empty).Any() && empty.GetProperty("total").GetInt32() == 0
        && empty.GetProperty("page").GetInt32() == 1 && empty.GetProperty("total_pages").GetInt32() == 1,
        "An empty directory must return page one.");

    await SaveNote(cli, home, fallback, "Recently updated archived note");
    var refreshed = await mcp.Tool("handoff_list", new { limit = 2, page = 2 });
    Check(ThreadIds(refreshed).SequenceEqual([active]) && refreshed.GetProperty("page").GetInt32() == 2,
        "Refreshing the same page number must use the current note order.");

    var read = await mcp.Tool("handoff_read", new { thread_id = active });
    Check(!read.TryGetProperty("summary", out _), "Main note reads must omit the duplicate summary field.");
    Check(read.GetProperty("thread_id").GetString() == active && read.GetProperty("markdown").GetString() == markdown
        && read.GetProperty("updated_at").GetString() == activeUpdatedAt,
        "The panel did not read the current CLI note and timestamp verbatim.");
    Check(read.TryGetProperty("summary_html", out var rendered) && rendered.ValueKind == JsonValueKind.String,
        "The note reader did not return rendered Markdown.");
    string html = rendered.GetString()!;
    Check(Regex.IsMatch(html, @"<h3>Goal .*?</h3>") && html.Contains("<h4>Current progress</h4>", StringComparison.Ordinal)
        && Regex.IsMatch(html, @"(?s)<blockquote>\s*<p>保留笔记</p>\s*</blockquote>")
        && Regex.IsMatch(html, @"(?s)<ul\b[^>]*>\s*<li\b[^>]*>Checklist\s*<ol\b[^>]*>.*?Render note.*?Read note.*?</ol>\s*</li>\s*</ul>"),
        "The note should have reader-level headings, a quote, and a genuinely nested ordered list.");
    var boxes = Regex.Matches(html, @"<input\b[^>]*>");
    Check(boxes.Count == 2 && boxes.All(box => box.Value.Contains("type=\"checkbox\"", StringComparison.Ordinal)
            && Regex.IsMatch(box.Value, @"\sdisabled[\s=/>]"))
        && Regex.IsMatch(boxes[0].Value, @"\schecked[\s=/>]") && !Regex.IsMatch(boxes[1].Value, @"\schecked[\s=/>]"),
        "The task list must retain both saved checkbox states and disable both controls.");
    Check(html.Contains("<code>look &lt;up&gt;</code>", StringComparison.Ordinal)
        && Regex.IsMatch(html, @"<pre><code[^>]*>&lt;raw&gt;\r?\n</code></pre>"),
        "Inline and fenced code must keep literal angle brackets.");
    Check(!Regex.IsMatch(html, @"<(?:a|img|script)\b", RegexOptions.IgnoreCase)
        && html.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", StringComparison.Ordinal)
        && html.Contains("Local file", StringComparison.Ordinal)
        && html.Contains("E:/Project/note.md", StringComparison.Ordinal)
        && html.Contains("https://example.invalid/autolink", StringComparison.Ordinal)
        && html.Contains("Remote image", StringComparison.Ordinal),
        "Markdown links, images, and inline HTML must remain inert in the panel.");

    string deeplyNested = string.Concat(Enumerable.Repeat("> ", 150)) + "<script>alert(1)</script>";
    await SaveNote(cli, home, active, deeplyNested);
    var fallbackRead = await mcp.Tool("handoff_read", new { thread_id = active });
    string? fallbackHtml = fallbackRead.GetProperty("summary_html").GetString();
    Check(fallbackRead.GetProperty("markdown").GetString() == deeplyNested
        && fallbackHtml is not null
        && Regex.Match(fallbackHtml, @"\A<pre>([^<]+)</pre>\s*\z") is { Success: true } plainText
        && WebUtility.HtmlDecode(plainText.Groups[1].Value) == deeplyNested,
        "A note that exceeds the Markdown nesting limit must remain readable as escaped plain text.");
    await mcp.Finish();

    JsonElement Annotations(string name) => tools.Single(tool => tool.GetProperty("name").GetString() == name).GetProperty("annotations");
}

static async Task VerifySelectionAndIndexAvailability(string home, string panel, string cli)
{
    Directory.CreateDirectory(home);
    string selected = NewId(), keeper = NewId();
    string database = CreateThreadIndex(home);
    AddThread(database, selected, "Selected thread", null, archived: false, updatedMs: 2);
    AddThread(database, keeper, "Keep in directory", null, archived: false, updatedMs: 1);
    WriteRollout(home, selected);
    WriteRollout(home, keeper);
    await SaveNote(cli, home, selected, "Selected note");
    await SaveNote(cli, home, keeper, "Visible note");
    await using var mcp = new McpClient(panel, home);

    var before = await mcp.Tool("handoff_list", new { selected_thread_id = selected, sort_by = "thread_updated", limit = 1 });
    Check(ThreadIds(before).SequenceEqual([selected]) && !before.GetProperty("selected_archived").GetBoolean()
        && before.GetProperty("selected_available").GetBoolean()
        && before.GetProperty("spawn_index_available").GetBoolean()
        && before.GetProperty("items")[0].GetProperty("child_note_count").GetInt32() == 0,
        "A verified selection must show its current archive status and a confirmed empty spawn count.");
    var empty = await mcp.Tool("handoff_children", new { thread_id = selected });
    Check(empty.GetProperty("spawn_index_available").GetBoolean() && empty.GetProperty("note_store_available").GetBoolean()
        && empty.GetProperty("total").GetInt32() == 0,
        "A usable empty spawn index must report a verified empty child directory.");
    Execute(database, "UPDATE backfill_state SET status = 'running' WHERE id = 1");
    var backfilling = await mcp.Tool("handoff_children", new { thread_id = selected });
    Check(!backfilling.GetProperty("spawn_index_available").GetBoolean(),
        "The child directory cannot classify a partially populated index as empty.");
    Execute(database, "UPDATE backfill_state SET status = 'complete' WHERE id = 1");
    var recovered = await mcp.Tool("handoff_children", new { thread_id = selected });
    Check(recovered.GetProperty("spawn_index_available").GetBoolean(),
        "The child directory must recover as soon as the index is complete.");

    Execute(database, "UPDATE threads SET archived = 1 WHERE id = $id", ("$id", selected));
    var refreshed = await mcp.Tool("handoff_list", new
    {
        selected_thread_id = selected,
        archive_status = "active",
        query = "Keep in directory",
        limit = 1,
    });
    Check(ThreadIds(refreshed).SequenceEqual([keeper]) && refreshed.GetProperty("selected_archived").GetBoolean()
        && refreshed.GetProperty("selected_available").GetBoolean(),
        "Refreshing must preserve a valid selection and report its updated status even when filters exclude its row.");
    var unverified = await mcp.Tool("handoff_list", new { selected_thread_id = NewId() });
    Check(unverified.GetProperty("selected_archived").ValueKind == JsonValueKind.Null,
        "An unverified selection must not be treated as an active thread.");

    Execute(database, "DROP TABLE thread_spawn_edges");
    var unavailable = await mcp.Tool("handoff_list", new { selected_thread_id = selected });
    Check(!unavailable.GetProperty("spawn_index_available").GetBoolean() && unavailable.GetProperty("selected_archived").GetBoolean()
        && unavailable.GetProperty("items").EnumerateArray().All(item => item.GetProperty("child_note_count").ValueKind == JsonValueKind.Null)
        && ThreadIds(unavailable).ToHashSet().SetEquals([selected, keeper]),
        "An unavailable spawn index must leave verified main notes and selection status readable, with unknown child counts.");
    var unknownChildren = await mcp.Tool("handoff_children", new { thread_id = selected });
    Check(!unknownChildren.GetProperty("spawn_index_available").GetBoolean() && !ThreadIds(unknownChildren).Any(),
        "An unavailable spawn index must explicitly report the child directory as unavailable.");
    var uncertain = await mcp.Tool("handoff_list", new { selected_thread_id = NewId() });
    Check(uncertain.GetProperty("selected_available").ValueKind == JsonValueKind.Null,
        "An unavailable spawn index cannot confirm that a missing group was removed.");
    await mcp.Finish();
}

static async Task VerifyRelativeSqliteHome(string home, string panel)
{
    string panelCwd = Directory.CreateDirectory(Path.Combine(home, "plugin")).FullName;
    string indexHome = Directory.CreateDirectory(Path.Combine(home, "index")).FullName;
    string database = CreateThreadIndex(indexHome);
    string thread = NewId();
    AddThread(database, thread, "Configured index", null, archived: true, updatedMs: 1);
    CreateThreadIndex(Directory.CreateDirectory(Path.Combine(panelCwd, "index")).FullName);
    var selection = new { selected_thread_id = thread };

    await using var mcp = new McpClient(panel, home, sqliteHome: "index", workingDirectory: panelCwd);
    var unavailable = await mcp.Tool("handoff_list", selection);
    var children = await mcp.Tool("handoff_children", new { thread_id = thread });
    foreach (var page in new[] { unavailable, children })
        Check(!page.GetProperty("spawn_index_available").GetBoolean()
            && page.GetProperty("index_warning").GetString() is { } warning
            && warning.Contains("absolute path", StringComparison.Ordinal)
            && warning.Contains("sqlite_home in $CODEX_HOME/config.toml", StringComparison.Ordinal),
            "A relative CODEX_SQLITE_HOME must explain how to select the index even when a database exists under the panel cwd.");

    File.WriteAllText(Path.Combine(home, "config.toml"), "sqlite_home = 'index'");
    var configured = await mcp.Tool("handoff_list", selection);
    Check(configured.GetProperty("spawn_index_available").GetBoolean()
        && configured.GetProperty("selected_archived").GetBoolean() && !configured.TryGetProperty("index_warning", out _),
        "The top-level sqlite_home must resolve relative to the user config and override the relative environment value.");
    await mcp.Finish();
}

static async Task VerifyTopicNotes(string home, string panel, string cli)
{
    Directory.CreateDirectory(home);
    string database = CreateThreadIndex(home);
    string thread = NewId(), other = NewId(), child = NewId(), legacy = NewId();
    foreach (var id in new[] { thread, other, child, legacy })
        AddThread(database, id, id == thread ? "New work" : "Other thread", null, archived: false, updatedMs: 1);
    WriteRollout(home, thread);
    WriteRollout(home, other);
    WriteRollout(home, legacy);
    WriteRollout(home, child, source: new { subagent = new { thread_spawn = new { parent_thread_id = thread } } });
    Execute(database, "INSERT INTO thread_spawn_edges VALUES ($parent, $child, 'closed')", ("$parent", thread), ("$child", child));
    await using var mcp = new McpClient(panel, home);

    var exact = await mcp.Tool("handoff_list", new { query = thread.ToUpperInvariant() });
    Check(ThreadIds(exact).SequenceEqual([thread]) && exact.GetProperty("items")[0].GetProperty("latest_at").ValueKind == JsonValueKind.Null
        && !ThreadIds(await mcp.Tool("handoff_list", new { query = child })).Any()
        && !ThreadIds(await mcp.Tool("handoff_list", new { query = NewId() })).Any(),
        "A complete UUID must find a verified empty main thread without adding unknown or child rows.");
    var emptyMain = await mcp.Tool("handoff_read", new { thread_id = thread });
    Check(!emptyMain.GetProperty("note_available").GetBoolean()
        && (await mcp.Tool("handoff_topics", new { thread_id = thread })).GetProperty("items").GetArrayLength() == 0
        && !exact.GetProperty("note_store_available").GetBoolean() && !File.Exists(MemoryDatabase(home)),
        "A verified new main thread must have an empty main note and topic directory.");
    await SaveTopic(cli, home, thread, "first-topic", "First topic on a new thread", "Created through the CLI");
    var initialPage = await mcp.Tool("handoff_list", new { query = thread, selected_thread_id = thread });
    Check(ThreadIds(initialPage).SequenceEqual([thread])
        && initialPage.GetProperty("note_store_available").GetBoolean() && initialPage.GetProperty("selected_available").GetBoolean()
        && (await mcp.Tool("handoff_read", new { thread_id = thread, note_id = "first-topic" })).GetProperty("body").GetString()
            == "Created through the CLI",
        "The Panel must find a CLI-created topic on refresh after an exact UUID selection in an empty store.");

    const string legacyMarkdown = "# Existing main note without fields";
    await SaveNote(cli, home, legacy, legacyMarkdown);
    Execute(MemoryDatabase(home), """
        DROP TABLE IF EXISTS topic_revisions;
        DROP TABLE IF EXISTS topic_fork_initializations;
        DROP TABLE IF EXISTS cleared_threads;
        PRAGMA user_version = 1;
        """);
    var migrated = await mcp.Tool("handoff_read", new { thread_id = legacy });
    Check(migrated.GetProperty("markdown").GetString() == legacyMarkdown
        && (await mcp.Tool("handoff_topics", new { thread_id = legacy })).GetProperty("items").GetArrayLength() == 0,
        "The Panel must open a version 1 note store and preserve its main note without requiring front matter.");

    const string firstId = "paths", secondId = "runtime";
    const string firstDescription = "输出目录, \"前缀\"和子目录";
    const string firstBody = "# Paths\n\nDetails without the note header.";
    await SaveTopic(cli, home, thread, firstId, firstDescription, firstBody);
    await SaveTopic(cli, home, thread, secondId, "Local runtime", "Other saved topic");
    await SaveTopic(cli, home, other, firstId, "Other thread's paths", "An independent topic");
    var second = await mcp.Tool("handoff_read", new { thread_id = thread, note_id = secondId });
    var topicOnly = await mcp.Tool("handoff_list");
    var topicOnlyRow = topicOnly.GetProperty("items").EnumerateArray()
        .Single(item => item.GetProperty("thread_id").GetString() == thread);
    Check(ThreadIds(topicOnly).ToHashSet().SetEquals([thread, other, legacy])
        && topicOnlyRow.GetProperty("latest_at").GetDateTimeOffset() == second.GetProperty("updated_at").GetDateTimeOffset(),
        "Threads with only topic notes must appear in the directory with latest note activity.");

    var directory = await mcp.Tool("handoff_topics", new { thread_id = thread });
    var topics = directory.GetProperty("items");
    Check(topics.GetArrayLength() == 2 && topics[0].GetProperty("id").GetString() == firstId
        && topics[0].GetProperty("description").GetString() == firstDescription
        && topics[0].EnumerateObject().Select(property => property.Name).Order().SequenceEqual(["description", "id", "updated_at"]),
        "The topic directory must expose scoped IDs and descriptions without main note or Markdown bodies.");
    await RunCli(cli, home, thread, null, "memory", "topics");
    await RunCli(cli, home, other, null, "memory", "read", "--note", firstId, "--thread", thread);
    var read = await mcp.Tool("handoff_read", new { thread_id = thread, note_id = firstId });
    Check(!read.TryGetProperty("summary", out _), "Topic reads must omit the duplicate summary field.");
    string? raw = read.GetProperty("markdown").GetString();
    string html = read.GetProperty("summary_html").GetString()!;
    Check(read.GetProperty("last_read_at").ValueKind == JsonValueKind.Null,
        "Topic listing, cross-thread CLI reads, and panel previews must leave a new topic unread.");
    Check(read.GetProperty("body").GetString() == firstBody
        && read.GetProperty("note_id").GetString() == firstId && read.GetProperty("description").GetString() == firstDescription
        && raw is not null && raw.StartsWith("---\ndescription: ", StringComparison.Ordinal)
        && html.Contains("<h3>Paths</h3>", StringComparison.Ordinal) && !html.Contains("description:", StringComparison.Ordinal),
        "The panel must preserve raw topic Markdown while rendering just the body.");

    const string mainMarkdown = "# Main checkpoint without YAML";
    await SaveNote(cli, home, thread, mainMarkdown);
    await RunCli(cli, home, thread, null, "memory", "read", "--note", "main");
    var main = await mcp.Tool("handoff_read", new { thread_id = thread });
    Check(main.GetProperty("markdown").GetString() == mainMarkdown && main.GetProperty("description").ValueKind == JsonValueKind.Null,
        "The main note must store plain Markdown without requiring or generating a description.");
    string? mainReadAt = main.GetProperty("last_read_at").GetString();
    Check(mainReadAt is not null, "Reading the main note must establish its own self-read time.");
    Check(raw == await RunCli(cli, home, thread, null, "memory", "read", "--note", firstId),
        "The CLI must deliver the same topic Markdown as the panel.");
    var topicReadAt = (await mcp.Tool("handoff_read", new { thread_id = thread, note_id = firstId })).GetProperty("last_read_at");
    Check(topicReadAt.ValueKind == JsonValueKind.String && topicReadAt.GetDateTimeOffset().Offset == TimeSpan.Zero,
        "A topic self-read must expose its UTC timestamp to the panel.");
    Check((await mcp.Tool("handoff_read", new { thread_id = thread, note_id = secondId })).GetProperty("last_read_at").ValueKind == JsonValueKind.Null
        && (await mcp.Tool("handoff_read", new { thread_id = other, note_id = firstId })).GetProperty("last_read_at").ValueKind == JsonValueKind.Null
        && (await mcp.Tool("handoff_read", new { thread_id = thread })).GetProperty("last_read_at").GetString() == mainReadAt,
        "A topic self-read must only affect the selected topic in the selected thread.");
    await RunCli(cli, home, other, null, "memory", "read", "--note", firstId, "--thread", thread);
    await SaveTopic(cli, home, thread, firstId, "Updated externally", "CLI edit");
    var updated = await mcp.Tool("handoff_read", new { thread_id = thread, note_id = firstId });
    Check(updated.GetProperty("body").GetString()!.Trim() == "CLI edit"
        && updated.GetProperty("last_read_at").GetString() == topicReadAt.GetString(),
        "Cross-thread reads, panel previews, and ordinary edits must preserve a topic's previous self-read time.");
    await RunCli(cli, home, thread, null, "memory", "delete", firstId);
    await mcp.ExpectError("handoff_read", new { thread_id = thread, note_id = firstId }, "note_not_found");
    var archivedTopicRead = await InvokeCli(cli, home, thread, null, "memory", "read", "--note", firstId);
    Check(archivedTopicRead.ExitCode == 1 && archivedTopicRead.Stdout.Length == 0
        && archivedTopicRead.Stderr.StartsWith("Failed [note_not_found]: ", StringComparison.Ordinal),
        "An archived topic must be unavailable for CLI self-reads.");
    var remainingTopics = (await mcp.Tool("handoff_topics", new { thread_id = thread })).GetProperty("items");
    Check(remainingTopics.GetArrayLength() == 1 && remainingTopics[0].GetProperty("id").GetString() == secondId
        && MemoryScalar(home, "SELECT COUNT(*) FROM topic_revisions WHERE thread_id = $id AND note_id = 'paths' AND archived = 0", thread) == 2
        && MemoryScalar(home, "SELECT COUNT(*) FROM topic_revisions WHERE thread_id = $id AND note_id = 'paths' AND archived = 1", thread) == 1
        && (await mcp.Tool("handoff_read", new { thread_id = thread, note_id = secondId })).GetProperty("body").GetString() == "Other saved topic"
        && (await mcp.Tool("handoff_read", new { thread_id = other, note_id = firstId })).GetProperty("body").GetString() == "An independent topic"
        && (await mcp.Tool("handoff_read", new { thread_id = thread })).GetProperty("markdown").GetString() == mainMarkdown,
        "Archiving must hide the selected topic while keeping its history, the main note, and other topics.");
    await SaveTopic(cli, home, thread, firstId, "Recreated topic", "New content under the same ID");
    var recreated = await mcp.Tool("handoff_read", new { thread_id = thread, note_id = firstId });
    Check(recreated.GetProperty("body").GetString() == "New content under the same ID"
        && recreated.GetProperty("last_read_at").ValueKind == JsonValueKind.Null,
        "Reusing an archived topic ID must display the new content with no inherited read time.");
    await RunCli(cli, home, thread, null, "memory", "read", "--note", firstId);
    Check((await mcp.Tool("handoff_read", new { thread_id = thread, note_id = firstId })).GetProperty("last_read_at").ValueKind == JsonValueKind.String,
        "A recreated topic must record its own self-read time.");
    await SaveTopic(cli, home, thread, secondId, "Description without a body", "");
    var descriptionOnly = await mcp.Tool("handoff_read", new { thread_id = thread, note_id = secondId });
    Check(descriptionOnly.GetProperty("note_available").GetBoolean() && descriptionOnly.GetProperty("body").GetString() == ""
        && descriptionOnly.GetProperty("summary_html").ValueKind == JsonValueKind.Null,
        "A topic with a valid description can be saved without a body.");

    const string largeDescription = "Paths, \"输出目录\"";
    const string largePrefix = "# Large topic\n\n  <tag>&正文</tag>";
    string largeBody = largePrefix + "\n\n" + new string('界', 7_500);
    string largeHeader = $"---\ndescription: {JsonSerializer.Serialize(largeDescription)}\n---\n";
    string saved = largeHeader + largeBody;
    var write = await InvokeCli(cli, home, thread, saved, "memory", "write", "--note", secondId);
    string sizeWarning = $"Warning [note_size]: Note '{secondId}' is ";
    Check(write.ExitCode == 0 && write.Stdout.StartsWith($"Note '{secondId}' updated. Stored size: ", StringComparison.Ordinal)
        && write.Stderr.StartsWith(sizeWarning, StringComparison.Ordinal),
        $"Expected the large topic to save with a size warning, got CLI exit {write.ExitCode}: {write.Stderr}");
    var largeRead = await InvokeCli(cli, home, thread, null, "memory", "read", "--note", secondId);
    Check(largeRead.ExitCode == 0 && largeRead.Stdout == saved && largeRead.Stderr.StartsWith("\n" + sizeWarning, StringComparison.Ordinal),
        $"Expected the full large topic with a size warning, got CLI exit {largeRead.ExitCode}: {largeRead.Stderr}");

    var rejected = await InvokeCli(cli, home, thread, $"---\ndescription: Oversized replacement\n---\n{largeBody}{largeBody}",
        "memory", "write", "--note", secondId);
    Check(rejected.ExitCode == 1 && rejected.Stdout.Length == 0
        && rejected.Stderr.StartsWith("Failed [note_too_large]: ", StringComparison.Ordinal),
        $"Expected the oversized replacement to be rejected, got CLI exit {rejected.ExitCode}: {rejected.Stderr}");
    var largeTopic = await mcp.Tool("handoff_read", new { thread_id = thread, note_id = secondId });
    var largeEntry = (await mcp.Tool("handoff_topics", new { thread_id = thread }))
        .GetProperty("items").EnumerateArray().Single(item => item.GetProperty("id").GetString() == secondId);
    Check(largeEntry.GetProperty("description").GetString() == largeDescription
        && largeTopic.GetProperty("description").GetString() == largeDescription
        && largeTopic.GetProperty("markdown").GetString() == saved
        && largeTopic.GetProperty("body").GetString() == largeBody,
        "A rejected replacement must leave the previous topic, including its description, Markdown, and body, visible in the panel.");
    await RunCli(cli, home, other, null, "memory", "delete", firstId);
    var otherSelected = await mcp.Tool("handoff_list", new { selected_thread_id = other });
    Check(otherSelected.GetProperty("selected_available").GetBoolean()
        && !ThreadIds(otherSelected).Contains(other)
        && !(await mcp.Tool("handoff_read", new { thread_id = other })).GetProperty("note_available").GetBoolean(),
        "Archiving the last topic must keep a verified thread selectable with an empty main note.");

    string source = NewId(), fork = NewId();
    string sourcePath = WriteRollout(home, source);
    AddThread(database, source, "Topic-only thread", null, archived: false, updatedMs: 1);
    await SaveTopic(cli, home, source, firstId, "Fork description", "Fork-time body");
    var atFork = await mcp.Tool("handoff_read", new { thread_id = source, note_id = firstId });
    WriteRollout(home, fork, archived: true, forkedFrom: source, timestamp: atFork.GetProperty("updated_at").GetString()!);
    await SaveTopic(cli, home, source, firstId, "New description", "Never inherited");
    await RunCli(cli, home, source, null, "memory", "delete", firstId);
    Check(!ThreadIds(await mcp.Tool("handoff_list")).Contains(source)
        && !CleanupIds(await mcp.Tool("handoff_cleanup")).Contains(source)
        && MemoryScalar(home, "SELECT COUNT(*) FROM topic_revisions WHERE thread_id = $id AND archived = 1", source) == 1,
        "A live thread with only archived topics must stay hidden from routine listing and outside deleted-thread cleanup.");
    File.Delete(sourcePath);
    Execute(database, "DELETE FROM threads WHERE id = $id", ("$id", source));
    Check(CleanupIds(await mcp.Tool("handoff_cleanup")).Contains(source)
        && MemoryScalar(home, "SELECT COUNT(*) FROM topic_fork_initializations WHERE thread_id = $id", fork) == 0,
        "A deleted topic-only source must appear in cleanup preview without initializing its fork.");
    var cleaned = await mcp.Tool("handoff_cleanup", new { thread_ids = new[] { source } });
    Check(CleanupIds(cleaned).SequenceEqual([source])
        && MemoryScalar(home, "SELECT COUNT(*) FROM topic_revisions WHERE thread_id = $id", source) == 0
        && MemoryScalar(home, "SELECT COUNT(*) FROM topic_fork_initializations WHERE thread_id = $id", source) == 0
        && MemoryScalar(home, "SELECT COUNT(*) FROM topic_fork_initializations WHERE thread_id = $id", fork) == 0
        && !ThreadIds(await mcp.Tool("handoff_list")).Contains(source),
        "Whole-thread cleanup must purge a deleted source containing only archived topics without initializing its fork.");
    Check((await mcp.Tool("handoff_topics", new { thread_id = fork })).GetProperty("items").GetArrayLength() == 0,
        "An ordinary fork first accessed after source cleanup must start without the purged topics.");
    await mcp.Finish();

    string brokenHome = Path.Combine(home, "broken");
    WriteRollout(brokenHome, thread);
    string brokenDatabase = MemoryDatabase(brokenHome);
    Directory.CreateDirectory(Path.GetDirectoryName(brokenDatabase)!);
    File.WriteAllText(brokenDatabase, "Unreadable SQLite database.");
    await using var broken = new McpClient(panel, brokenHome);
    await broken.ExpectError("handoff_list", new { query = thread }, "panel_error");
    await broken.ExpectError("handoff_read", new { thread_id = thread }, "panel_error");
    await broken.Finish();
}

static async Task VerifyUnarchivedForkAfterTopicArchive(string home, string panel, string cli)
{
    string source = NewId(), fork = NewId();
    WriteRollout(home, source);
    await using var mcp = new McpClient(panel, home);
    const string noteId = "fork-topic";
    await SaveTopic(cli, home, source, noteId, "Fork-time description", "Fork-time body");
    var atFork = await mcp.Tool("handoff_read", new { thread_id = source, note_id = noteId });
    string archivedPath = WriteRollout(home, fork, archived: true, forkedFrom: source, timestamp: atFork.GetProperty("updated_at").GetString()!,
        metadataPadding: 5 * 1024 * 1024);
    await SaveTopic(cli, home, source, noteId, "Later description", "Later body");
    Task<string> pending;
    using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = MemoryDatabase(home), Pooling = false }.ToString()))
    {
        database.Open();
        using var writer = database.BeginTransaction(deferred: false);
        pending = RunCli(cli, home, source, null, "memory", "delete", noteId);
        Check(!pending.IsCompleted, "The topic archive must still be pending when the fork is unarchived.");
        // Move the original rollout while the topic archive request is pending and cannot commit.
        File.Move(archivedPath, Path.Combine(home, "sessions", Path.GetFileName(archivedPath)));
        writer.Commit();
    }
    await pending;
    Check((await mcp.Tool("handoff_topics", new { thread_id = source })).GetProperty("items").GetArrayLength() == 0
        && MemoryScalar(home, "SELECT COUNT(*) FROM topic_fork_initializations WHERE thread_id = $id", fork) == 0,
        "A CLI archive must hide the source topic in the Panel without depending on the unarchived fork's rollout.");
    string topics = await RunCli(cli, home, fork, null, "memory", "topics");
    Check(topics == $"## Topic notes\n\n- `{noteId}` — Fork-time description\n"
        && await RunCli(cli, home, fork, null, "memory", "read", "--note", noteId) == atFork.GetProperty("markdown").GetString(),
        "The unarchived large-header fork must inherit the source topic as of its birth.");
    await mcp.Finish();
}

static async Task VerifyChildDirectory(string home, string panel, string cli)
{
    Directory.CreateDirectory(home);
    await using var mcp = new McpClient(panel, home);
    string main = NewId(), childOnly = NewId(), direct = NewId(), intermediate = NewId(), nested = NewId();
    string fork = NewId(), attached = NewId();
    string database = CreateThreadIndex(home);
    AddThread(database, main, "Main with its own note", null, archived: false, updatedMs: 0);
    AddThread(database, childOnly, "Archived child-only main", null, archived: true, updatedMs: 0);
    AddThread(database, direct, "Direct child", "Task preview", archived: false, updatedMs: 0);
    AddThread(database, intermediate, "Child without a note", null, archived: false, updatedMs: 0);
    AddThread(database, nested, "", null, archived: true, updatedMs: 0);
    AddThread(database, fork, "Ordinary fork", null, archived: false, updatedMs: 0);
    AddThread(database, attached, "Attached thread", null, archived: false, updatedMs: 0);
    Execute(database, """
        UPDATE threads SET agent_nickname = 'Nested reviewer', agent_path = '/root/worker/principal_language' WHERE id = $nested;
        UPDATE threads SET agent_nickname = 'Legacy nickname' WHERE id = $direct;
        UPDATE threads SET attached_thread_parent_id = $main WHERE id = $attached;
        INSERT INTO thread_spawn_edges VALUES ($childOnly, $direct, 'running'), ($childOnly, $intermediate, 'closed'),
            ($intermediate, $nested, 'closed');
        """, ("$main", main), ("$childOnly", childOnly), ("$direct", direct), ("$intermediate", intermediate),
        ("$nested", nested), ("$attached", attached));

    WriteRollout(home, main);
    await SaveNote(cli, home, main, "Main note");
    WriteRollout(home, childOnly, archived: true);
    WriteRollout(home, direct, source: new { subagent = new { thread_spawn = new { parent_thread_id = childOnly } } });
    await SaveNote(cli, home, direct, "Direct note");
    string directUpdatedAt = NoteUpdatedAt(home, direct);
    WriteRollout(home, intermediate, source: new { subagent = new { thread_spawn = new { parent_thread_id = childOnly } } });
    WriteRollout(home, fork, forkedFrom: main);
    await SaveNote(cli, home, fork, "Independent fork note");
    WriteRollout(home, attached, forkedFrom: main, attached: true);
    await SaveNote(cli, home, attached, "Exclude attached note");
    WriteRollout(home, nested, archived: true, source: new { subagent = new { thread_spawn = new { parent_thread_id = intermediate } } });
    await SaveNote(cli, home, nested, "Nested note");
    string nestedUpdatedAt = NoteUpdatedAt(home, nested);

    var groups = await mcp.Tool("handoff_list");
    Check(ThreadIds(groups).SequenceEqual([childOnly, fork, main]), "Only verified main threads should appear in the directory.");
    var group = groups.GetProperty("items")[0];
    Check(group.GetProperty("child_note_count").GetInt32() == 2
        && group.GetProperty("latest_at").GetString() == nestedUpdatedAt
        && group.GetProperty("archived").GetBoolean(),
        "An archived main with only child notes must show the count and newest descendant note time.");
    var childOnlyMainNote = await mcp.Tool("handoff_read", new { thread_id = childOnly });
    Check(childOnlyMainNote.GetProperty("markdown").ValueKind == JsonValueKind.Null,
        "A main thread with only child notes must have an empty main note.");
    var own = groups.GetProperty("items")[2];
    Check(own.GetProperty("child_note_count").GetInt32() == 0,
        "A main note must be shown even when it has no child notes.");

    var children = await mcp.Tool("handoff_children", new { thread_id = childOnly, limit = 1 });
    var nestedRow = children.GetProperty("items")[0];
    Check(children.GetProperty("total").GetInt32() == 2 && children.GetProperty("total_pages").GetInt32() == 2
        && ThreadIds(children).SequenceEqual([nested])
        && nestedRow.GetProperty("parent_thread_id").GetString() == intermediate
        && nestedRow.GetProperty("title").GetString() == "/root/worker/principal_language" && nestedRow.GetProperty("archived").GetBoolean(),
        "Child notes must follow nesting through note-less intermediaries and list newest first.");
    var directPage = await mcp.Tool("handoff_children", new { thread_id = childOnly, limit = 1, page = 3 });
    var directRow = directPage.GetProperty("items")[0];
    Check(ThreadIds(directPage).SequenceEqual([direct]) && directPage.GetProperty("page").GetInt32() == 2
        && directRow.GetProperty("parent_thread_id").GetString() == childOnly && directRow.GetProperty("preview").GetString() == "Task preview"
        && directRow.GetProperty("title").ValueKind == JsonValueKind.Null
        && directRow.GetProperty("latest_at").GetString() == directUpdatedAt,
        "A child without a recorded agent path must leave the title empty for the UUID label.");
    var named = await mcp.Tool("handoff_children", new { thread_id = childOnly, query = "/WORKER/PRINCIPAL_LANGUAGE" });
    Check(ThreadIds(named).SequenceEqual([nested]), "Child search must match the canonical path case-insensitively.");
    var noChildren = await mcp.Tool("handoff_children", new { thread_id = main });
    Check(!ThreadIds(noChildren).Any(), "Ordinary forks and attached sessions are outside the spawned child directory.");
    var read = await mcp.Tool("handoff_read", new { thread_id = nested });
    Check(read.GetProperty("markdown").GetString() == "Nested note" && read.GetProperty("note_available").GetBoolean(),
        "The standard note reader must open a nested note.");
    await mcp.Finish();
}

static async Task VerifyForkDirectory(string home, string panel, string cli)
{
    Directory.CreateDirectory(home);
    await using var mcp = new McpClient(panel, home);
    string original = NewId(), firstFork = NewId(), secondFork = NewId();
    string originalEarly = NewId(), originalLate = NewId(), originallyEmpty = NewId();
    string forkEarly = NewId(), forkLate = NewId(), own = NewId();
    string database = CreateThreadIndex(home);
    foreach (string root in new[] { original, firstFork, secondFork })
        AddThread(database, root, "Main thread", null, archived: root == original, updatedMs: 0);
    string originalPath = WriteRollout(home, original, archived: true);

    AddChild(originalEarly, original, archived: true, path: "/root/original_reviewer");
    AddChild(originallyEmpty, original);
    await SaveNote(cli, home, originalEarly, "Original note before first fork");
    string firstCutoff = NoteUpdatedAt(home, originalEarly);
    string firstForkPath = WriteRollout(home, firstFork, forkedFrom: original, timestamp: firstCutoff);

    await SaveNote(cli, home, originalEarly, "Post-fork change belongs to original");
    await SaveNote(cli, home, originallyEmpty, "Note first saved after the fork");
    AddChild(originalLate, original);
    await SaveNote(cli, home, originalLate, "Child created after the first fork");

    AddChild(forkEarly, firstFork);
    await SaveNote(cli, home, forkEarly, "First fork note before the second fork");
    string secondCutoff = NoteUpdatedAt(home, forkEarly);
    string secondForkPath = WriteRollout(home, secondFork, forkedFrom: firstFork,
        timestamp: secondCutoff);
    Execute(MemoryDatabase(home), """
        INSERT INTO memory_revisions (thread_id, summary, updated_us, effective_us)
        SELECT thread_id, NULL, updated_us + 1, effective_us + 1 FROM memory_revisions
        WHERE thread_id = $id ORDER BY effective_us DESC, revision DESC LIMIT 1
        """, ("$id", forkEarly));
    AddChild(forkLate, firstFork);
    await SaveNote(cli, home, forkLate, "Child created after the second fork");
    AddChild(own, secondFork);
    await SaveNote(cli, home, own, "Own fork note");

    using (var compressor = new Compressor())
        File.WriteAllBytes(originalPath + ".zst", compressor.Wrap(File.ReadAllBytes(originalPath)).ToArray());
    File.Delete(originalPath);
    string activeSegment = secondForkPath[..^".jsonl".Length] + "_" + NewId() + ".jsonl";
    File.WriteAllText(activeSegment, JsonSerializer.Serialize(new
    {
        type = "session_meta",
        payload = new { id = secondFork, timestamp = "2026-01-01T00:00:00Z", source = "vscode" },
    }) + "\n");
    Execute(database, """
        UPDATE threads SET rollout_path = CASE id WHEN $original THEN $archived WHEN $first THEN $first_path ELSE $active END;
        """, ("$original", original), ("$archived", originalPath), ("$first", firstFork), ("$first_path", firstForkPath),
        ("$active", activeSegment));

    var ownOnly = await mcp.Tool("handoff_children", new { thread_id = secondFork });
    Check(ownOnly.GetProperty("can_include_inherited").GetBoolean() && ThreadIds(ownOnly).SequenceEqual([own])
        && ownOnly.GetProperty("inheritance_status").GetString() == "available"
        && !ownOnly.GetProperty("items")[0].GetProperty("inherited").GetBoolean(),
        "A fork using a later active segment must show only its own notes and still offer inheritance from its original rollout.");

    using (new FileStream(secondForkPath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var lockedRoot = await mcp.Tool("handoff_children", new { thread_id = secondFork, include_inherited = true });
        Check(ThreadIds(lockedRoot).SequenceEqual([own]) && lockedRoot.GetProperty("spawn_index_available").GetBoolean()
            && lockedRoot.GetProperty("inheritance_status").GetString() == "unavailable",
            "A locked original fork rollout must keep the fork's own notes and report the unverified ancestry.");
        await CheckAncestryError(forkEarly);
    }

    using (new FileStream(originalPath + ".zst", FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var lockedAncestor = await mcp.Tool("handoff_children", new { thread_id = secondFork, include_inherited = true });
        var directSnapshot = await mcp.Tool("handoff_read", new { thread_id = forkEarly, from_fork = secondFork });
        var afterCutoff = await mcp.Tool("handoff_read", new { thread_id = forkLate, from_fork = secondFork });
        Check(ThreadIds(lockedAncestor).SequenceEqual([own, forkEarly])
            && lockedAncestor.GetProperty("inheritance_status").GetString() == "partial"
            && directSnapshot.GetProperty("markdown").GetString() == "First fork note before the second fork"
            && afterCutoff.GetProperty("markdown").ValueKind == JsonValueKind.Null,
            "An inaccessible grandparent must keep verified history and known absences for the direct parent.");
        await CheckAncestryError(originalEarly);
    }

    var inherited = await mcp.Tool("handoff_children", new { thread_id = secondFork, include_inherited = true });
    Check(ThreadIds(inherited).SequenceEqual([own, forkEarly, originalEarly])
        && inherited.GetProperty("inheritance_status").GetString() == "available"
        && inherited.GetProperty("items").EnumerateArray().Skip(1).All(row => row.GetProperty("inherited").GetBoolean()
            && row.GetProperty("preview").ValueKind == JsonValueKind.Null),
        "Once the original rollouts can be read, the inherited view must restore every eligible snapshot.");
    var archived = inherited.GetProperty("items")[2];
    Check(archived.GetProperty("archived").GetBoolean() && archived.GetProperty("title").GetString() == "/root/original_reviewer"
        && archived.GetProperty("latest_at").GetString() == firstCutoff,
        "An archived ancestor child must retain its historical note time and agent label.");

    var originalSnapshot = await mcp.Tool("handoff_read", new { thread_id = originalEarly, from_fork = secondFork });
    var forkSnapshot = await mcp.Tool("handoff_read", new { thread_id = forkEarly, from_fork = secondFork });
    var unavailable = await mcp.Tool("handoff_read", new { thread_id = originalLate, from_fork = secondFork });
    var current = await mcp.Tool("handoff_read", new { thread_id = originalEarly });
    var cleared = await mcp.Tool("handoff_read", new { thread_id = forkEarly });
    Check(originalSnapshot.GetProperty("markdown").GetString() == "Original note before first fork"
        && forkSnapshot.GetProperty("markdown").GetString() == "First fork note before the second fork"
        && unavailable.GetProperty("markdown").ValueKind == JsonValueKind.Null
        && cleared.GetProperty("markdown").ValueKind == JsonValueKind.Null
        && current.GetProperty("markdown").GetString() == "Post-fork change belongs to original",
        "Inherited note reads must use the same ancestry cutoffs as the directory without altering current notes.");

    var unforked = await mcp.Tool("handoff_children", new { thread_id = original, include_inherited = true });
    Check(!unforked.GetProperty("can_include_inherited").GetBoolean() && unforked.GetProperty("total").GetInt32() == 3
        && unforked.GetProperty("inheritance_status").GetString() == "none",
        "A non-forked thread has only notes from its own subagents.");

    File.WriteAllText(secondForkPath, JsonSerializer.Serialize(new
    {
        type = "session_meta",
        payload = new { id = secondFork, timestamp = firstCutoff, source = "vscode", forked_from_id = "invalid" },
    }) + "\n");
    var malformed = await mcp.Tool("handoff_children", new { thread_id = secondFork });
    Check(malformed.GetProperty("inheritance_status").GetString() == "unavailable",
        "A malformed fork link must not classify the thread as an ordinary main thread.");

    Execute(database, "DROP TABLE thread_spawn_edges");
    var unavailableSnapshot = await mcp.Request("tools/call", new
    {
        name = "handoff_read",
        arguments = new { thread_id = originalEarly, from_fork = secondFork },
    });
    Check(unavailableSnapshot.GetProperty("isError").GetBoolean(),
        "An unavailable spawn index must return an error for a historical child read.");
    await mcp.Finish();

    async Task CheckAncestryError(string child)
    {
        var result = await mcp.Request("tools/call", new
        {
            name = "handoff_read",
            arguments = new { thread_id = child, from_fork = secondFork },
        });
        Check(result.GetProperty("isError").GetBoolean()
            && result.GetProperty("content")[0].GetProperty("text").GetString()!.Contains("fork ancestry", StringComparison.OrdinalIgnoreCase),
            "An uncertain ancestor cutoff must return an ancestry error rather than an empty snapshot.");
    }

    void AddChild(string child, string parent, bool archived = false, string? path = null)
    {
        AddThread(database, child, "Live title", "Live task preview", archived, updatedMs: 0);
        Execute(database, """
            UPDATE threads SET agent_nickname = 'Archived nickname', agent_path = $path WHERE id = $child;
            INSERT INTO thread_spawn_edges VALUES ($parent, $child, 'closed');
            """, ("$path", path), ("$child", child), ("$parent", parent));
        WriteRollout(home, child, archived, source: new { subagent = new { thread_spawn = new { parent_thread_id = parent } } });
    }
}

static async Task VerifySubagentTopicOwners(string home, string panel, string cli)
{
    Directory.CreateDirectory(home);
    await using var mcp = new McpClient(panel, home);
    string root = NewId(), child = NewId(), mixed = NewId();
    string early = NewId(), beforeArchive = NewId(), atArchive = NewId();
    string database = CreateThreadIndex(home);
    foreach (string id in new[] { root, child, mixed, early, beforeArchive, atArchive })
        AddThread(database, id, "Thread", null, archived: false, updatedMs: 0);
    Execute(database, "INSERT INTO thread_spawn_edges VALUES ($root, $child, 'closed'), ($root, $mixed, 'closed')",
        ("$root", root), ("$child", child), ("$mixed", mixed));
    WriteRollout(home, root);
    var subagent = new { subagent = new { thread_spawn = new { parent_thread_id = root } } };
    WriteRollout(home, child, source: subagent);
    WriteRollout(home, mixed, source: subagent);

    const string shared = "shared";
    await SaveTopic(cli, home, child, shared, "Before fork", "Historical subagent body");
    var first = await ReadTopic(child, shared);
    string firstAt = first.GetProperty("updated_at").GetString()!;
    WriteRollout(home, early, forkedFrom: root, timestamp: firstAt);
    var mainDirectory = await mcp.Tool("handoff_list");
    var childDirectory = await mcp.Tool("handoff_children", new { thread_id = root });
    var noMain = await mcp.Tool("handoff_read", new { thread_id = child });
    Check(ThreadIds(mainDirectory).SequenceEqual([root]) && ThreadIds(childDirectory).SequenceEqual([child])
        && mainDirectory.GetProperty("items")[0].GetProperty("child_note_count").GetInt32() == 1
        && mainDirectory.GetProperty("items")[0].GetProperty("latest_at").GetString() == firstAt
        && childDirectory.GetProperty("items")[0].GetProperty("latest_at").GetString() == firstAt
        && !noMain.GetProperty("note_available").GetBoolean() && noMain.GetProperty("has_topics").GetBoolean(),
        "A saved subagent topic alone must make its main thread and owner discoverable.");
    await RunCli(cli, home, child, null, "memory", "read", "--note", shared);
    Check((await ReadTopic(child, shared)).GetProperty("last_read_at").ValueKind == JsonValueKind.String
        && (await ReadTopic(child, shared, early)).GetProperty("last_read_at").ValueKind == JsonValueKind.Null,
        "A subagent's self-read time must appear in its current topic and stay hidden in the fork's inherited view.");

    await SaveTopic(cli, home, child, shared, "Updated after fork", "Updated subagent body");
    await RunCli(cli, home, child, null, "memory", "delete", shared);
    long archiveAt = MemoryScalar(home, """
        SELECT effective_us FROM topic_revisions
        WHERE thread_id = $id AND note_id = 'shared' AND archived = 1
        """, child);
    WriteRollout(home, beforeArchive, forkedFrom: root, timestamp: FormatTime(archiveAt - 1));
    WriteRollout(home, atArchive, forkedFrom: root, timestamp: FormatTime(archiveAt));
    var noTopics = await mcp.Tool("handoff_read", new { thread_id = child });
    Check(!(await mcp.Tool("handoff_list")).GetProperty("items").EnumerateArray().Any()
        && (await Topics(child)).GetArrayLength() == 0
        && !noTopics.GetProperty("note_available").GetBoolean() && !noTopics.GetProperty("has_topics").GetBoolean(),
        "A currently archived last topic must leave no current child note group.");
    var archivedNow = await mcp.Tool("handoff_children", new { thread_id = early, include_inherited = true });
    Check(ThreadIds(archivedNow).SequenceEqual([child]) && (await Topics(child, early)).GetArrayLength() == 1,
        "A historical topic-only child must remain discoverable while it has no current notes.");

    await SaveTopic(cli, home, child, shared, "Recreated", "Current subagent body");
    await SaveTopic(cli, home, child, "late", "Created after archive", "Never inherited by any test fork");
    await SaveTopic(cli, home, root, shared, "Root topic", "Root body");
    await SaveNote(cli, home, mixed, "Mixed owner main note");
    await SaveTopic(cli, home, mixed, shared, "Mixed owner topic", "Mixed owner body");
    string mixedLatest = (await ReadTopic(mixed, shared)).GetProperty("updated_at").GetString()!;
    var currentGroup = (await mcp.Tool("handoff_list")).GetProperty("items")[0];
    var currentChildren = await mcp.Tool("handoff_children", new { thread_id = root });
    Check(currentGroup.GetProperty("child_note_count").GetInt32() == 2
        && currentGroup.GetProperty("latest_at").GetString() == mixedLatest
        && ThreadIds(currentChildren).SequenceEqual([mixed, child])
        && currentChildren.GetProperty("items")[0].GetProperty("latest_at").GetString() == mixedLatest,
        "A subagent with both note types must count once and take its newest note timestamp.");
    Check((await ReadTopic(root, shared)).GetProperty("body").GetString() == "Root body"
        && (await ReadTopic(child, shared)).GetProperty("body").GetString() == "Current subagent body"
        && (await ReadTopic(mixed, shared)).GetProperty("body").GetString() == "Mixed owner body"
        && (await mcp.Tool("handoff_read", new { thread_id = mixed })).GetProperty("markdown").GetString() == "Mixed owner main note"
        && (await Topics(root)).GetArrayLength() == 1 && (await Topics(child)).GetArrayLength() == 2,
        "Identical topic IDs must identify distinct notes under each verified thread.");

    var earlyChildren = await mcp.Tool("handoff_children", new { thread_id = early, include_inherited = true });
    var earlyRow = earlyChildren.GetProperty("items")[0];
    var earlyMain = await mcp.Tool("handoff_read", new { thread_id = child, from_fork = early });
    var earlyTopics = await Topics(child, early);
    var earlyNote = await ReadTopic(child, shared, early);
    Check(ThreadIds(earlyChildren).SequenceEqual([child]) && earlyRow.GetProperty("inherited").GetBoolean()
        && earlyRow.GetProperty("latest_at").GetString() == firstAt
        && !earlyMain.GetProperty("note_available").GetBoolean() && earlyMain.GetProperty("has_topics").GetBoolean()
        && earlyTopics.GetArrayLength() == 1 && earlyTopics[0].GetProperty("description").GetString() == "Before fork"
        && earlyNote.GetProperty("body").GetString() == "Historical subagent body"
        && earlyNote.GetProperty("last_read_at").ValueKind == JsonValueKind.Null,
        "Historical listing and reads must find a topic-only subagent and use the same pre-fork revision.");

    var before = await Topics(child, beforeArchive);
    var archived = await mcp.Tool("handoff_read", new { thread_id = child, from_fork = atArchive });
    Check(before.GetArrayLength() == 1 && before[0].GetProperty("description").GetString() == "Updated after fork"
        && (await ReadTopic(child, shared, beforeArchive)).GetProperty("body").GetString() == "Updated subagent body"
        && (await Topics(child, atArchive)).GetArrayLength() == 0
        && !archived.GetProperty("note_available").GetBoolean() && !archived.GetProperty("has_topics").GetBoolean()
        && !ThreadIds(await mcp.Tool("handoff_children", new { thread_id = atArchive, include_inherited = true })).Any(),
        "Historical scopes must apply the archive's effective time and exclude later revisions and new topics.");
    await mcp.ExpectError("handoff_read", new { thread_id = child, from_fork = early, note_id = "late" }, "note_not_found");
    await mcp.ExpectError("handoff_read", new { thread_id = child, from_fork = atArchive, note_id = shared }, "note_not_found");
    await mcp.ExpectError("handoff_read", new { thread_id = root, from_fork = early, note_id = shared }, "note_not_found");
    Check((await Topics(root, early)).GetArrayLength() == 0, "Historical topic reads must be scoped to verified subagents.");

    await SaveNote(cli, home, root, "Parent at spawn");
    string spawned = NewId();
    AddThread(database, spawned, "New child", null, archived: false, updatedMs: 0);
    Execute(database, "INSERT INTO thread_spawn_edges VALUES ($root, $child, 'running')",
        ("$root", root), ("$child", spawned));
    WriteRollout(home, spawned, timestamp: NoteUpdatedAt(home, root), source: subagent);
    await SaveNote(cli, home, root, "Later parent note");
    await SaveTopic(cli, home, root, shared, "Later root topic", "Later root body");
    var spawnedMain = await mcp.Tool("handoff_read", new { thread_id = spawned });
    Check(!spawnedMain.GetProperty("note_available").GetBoolean() && !spawnedMain.GetProperty("has_topics").GetBoolean()
        && (await Topics(spawned)).GetArrayLength() == 0,
        "Opening a new subagent in the panel must leave its main note and topic directory empty.");
    await mcp.ExpectError("handoff_read", new { thread_id = spawned, note_id = shared }, "note_not_found");
    Check(await RunCli(cli, home, spawned, null, "memory", "read", "--parent", "--note", "main") == "Later parent note"
        && await RunCli(cli, home, spawned, null, "memory", "read", "--parent", "--note", shared)
            == (await ReadTopic(root, shared)).GetProperty("markdown").GetString(),
        "An explicit parent read must return the current notes displayed under the parent.");
    Check((await mcp.Tool("handoff_read", new { thread_id = root })).GetProperty("last_read_at").ValueKind == JsonValueKind.Null
        && (await ReadTopic(root, shared)).GetProperty("last_read_at").ValueKind == JsonValueKind.Null
        && !ThreadIds(await mcp.Tool("handoff_children", new { thread_id = root })).Contains(spawned),
        "Parent reads must leave self-read times unchanged and keep a subagent with no saved notes out of the directory.");

    Execute(database, "UPDATE backfill_state SET status = 'running' WHERE id = 1");
    Check((await mcp.Tool("handoff_read", new { thread_id = child })).GetProperty("note_available").ValueKind == JsonValueKind.Null,
        "An unavailable subagent index must leave a topic-only owner's missing main state unknown.");
    await mcp.ExpectError("handoff_topics", new { thread_id = child }, "thread_unavailable");
    await mcp.Finish();

    async Task<JsonElement> Topics(string owner, string? fork = null) =>
        (fork is null
            ? await mcp.Tool("handoff_topics", new { thread_id = owner })
            : await mcp.Tool("handoff_topics", new { thread_id = owner, from_fork = fork })).GetProperty("items");

    Task<JsonElement> ReadTopic(string owner, string id, string? fork = null) =>
        fork is null
            ? mcp.Tool("handoff_read", new { thread_id = owner, note_id = id })
            : mcp.Tool("handoff_read", new { thread_id = owner, note_id = id, from_fork = fork });

    static string FormatTime(long timestamp) => DateTime.UnixEpoch.AddTicks(checked(timestamp * 10))
        .ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
}

static async Task VerifyCleanup(string home, string panel, string cli)
{
    Directory.CreateDirectory(home);
    await using var mcp = new McpClient(panel, home);
    string parent = NewId(), fork = NewId(), deletedChild = NewId(), archived = NewId(), restored = NewId(), searchOnly = NewId();
    string parentPath = WriteRollout(home, parent);
    string deletedChildPath = WriteRollout(home, deletedChild, source: new { subagent = new { thread_spawn = new { parent_thread_id = parent } } });
    string restoredPath = WriteRollout(home, restored);
    string archivePath = WriteRollout(home, archived, archived: true);
    string indexedPath = WriteRollout(home, searchOnly, withMessage: true);
    const string snapshot = "Save this version for the archived fork";
    await SaveNote(cli, home, parent, snapshot);
    string snapshotUpdatedAt = NoteUpdatedAt(home, parent);
    const string noteId = "archive";
    const string topicSnapshot = "Fork-time topic contents";
    await SaveTopic(cli, home, parent, noteId, "Notes at fork creation", topicSnapshot);
    await RunCli(cli, home, parent, null, "memory", "read", "--note", noteId);
    var topic = await mcp.Tool("handoff_read", new { thread_id = parent, note_id = noteId });
    Check(topic.GetProperty("last_read_at").ValueKind == JsonValueKind.String,
        "The source topic must have a self-read time before it is inherited.");
    string forkBirth = topic.GetProperty("updated_at").GetString()!;
    string forkPath = WriteRollout(home, fork, archived: true, forkedFrom: parent, timestamp: forkBirth);
    await SaveNote(cli, home, parent, "Parent note updated after the fork");
    await SaveTopic(cli, home, parent, noteId, "Later description", "Never inherited");
    var initialForkTopic = await mcp.Tool("handoff_read", new { thread_id = fork, note_id = noteId });
    Check(initialForkTopic.GetProperty("body").GetString() == topicSnapshot
        && initialForkTopic.GetProperty("last_read_at").ValueKind == JsonValueKind.Null,
        "The archived fork must initialize the source topic without inheriting its self-read time.");
    await RunCli(cli, home, parent, null, "memory", "delete", noteId);
    Check(MemoryScalar(home, "SELECT COUNT(*) FROM topic_revisions WHERE thread_id = $id AND archived = 1", parent) == 1,
        "The source topic archive must stay in storage until deleted-thread cleanup.");
    await SaveNote(cli, home, deletedChild, "Deleted subagent's note");
    await SaveTopic(cli, home, deletedChild, noteId, "Deleted subagent's topic", "This topic will be cleaned up.");
    await RunCli(cli, home, deletedChild, null, "memory", "read", "--note", noteId);
    Check(MemoryScalar(home, "SELECT COUNT(*) FROM topic_reads WHERE thread_id = $id", deletedChild) == 1,
        "Cleanup needs a saved topic read timestamp for the deleted subagent.");
    await RunCli(cli, home, fork, null, "memory", "read", "--note", noteId);
    string? forkReadAt = (await mcp.Tool("handoff_read", new { thread_id = fork, note_id = noteId })).GetProperty("last_read_at").GetString();
    Check(forkReadAt is not null, "The fork must have its own self-read timestamp before source cleanup.");
    await SaveNote(cli, home, restored, "Restored after preview");
    await SaveNote(cli, home, archived, "Keep archived notes");
    await RunCli(cli, home, parent, null, "memory", "read", "--note", "main", "--thread", archived);
    JsonElement archivePreview = await mcp.Tool("handoff_read", new { thread_id = archived });
    Check(archivePreview.GetProperty("markdown").GetString() == "Keep archived notes"
        && archivePreview.GetProperty("last_read_at").ValueKind == JsonValueKind.Null,
        "Cross-thread reads and panel previews must leave the current note's self-read timestamp unset.");
    foreach (string id in new[] { parent, deletedChild, archived })
        await RunCli(cli, home, id, null, "memory", "read", "--note", "main");
    var archivedRead = (await mcp.Tool("handoff_read", new { thread_id = archived })).GetProperty("last_read_at");
    Check(archivedRead.ValueKind == JsonValueKind.String && archivedRead.GetDateTimeOffset().Offset == TimeSpan.Zero,
        "A self-read must expose a UTC timestamp to the panel.");
    var indexed = JsonSerializer.Deserialize<JsonElement>(await RunCli(cli, home, null, null,
        "search", "Cache this message", "--rollout", indexedPath, "--since", "2026-01-01T00:00:00Z"));
    Check(indexed.GetProperty("items").GetArrayLength() == 1, "Could not build the rollout index fixture.");
    foreach (string path in new[] { parentPath, deletedChildPath, restoredPath, indexedPath })
        File.Delete(path);

    string[] confirmed = [parent, deletedChild, restored, archived, searchOnly];
    var unavailable = await mcp.Tool("handoff_cleanup", new { thread_ids = confirmed });
    Check(unavailable.GetProperty("status").GetString() == "unavailable" && unavailable.GetProperty("thread_ids").GetArrayLength() == 0,
        "Cleanup must require a readable Codex index before deleting notes.");
    string database = CreateThreadIndex(home, backfill: "running");
    unavailable = await mcp.Tool("handoff_cleanup", new { thread_ids = confirmed });
    Check(unavailable.GetProperty("status").GetString() == "unavailable",
        "Cleanup must wait for the local Codex index backfill.");
    Execute(database, "UPDATE backfill_state SET status = 'complete' WHERE id = 1");

    Execute(database, "INSERT INTO thread_spawn_edges VALUES ($parent, $child, 'closed')", ("$parent", parent), ("$child", deletedChild));
    var protectedTree = await mcp.Tool("handoff_cleanup");
    Check(CleanupIds(protectedTree).Order().SequenceEqual(new[] { restored, searchOnly }.Order()),
        "A surviving spawn edge must protect both ends during cleanup preview.");
    Execute(database, "DELETE FROM thread_spawn_edges");
    var preview = await mcp.Tool("handoff_cleanup");
    Check(CleanupIds(preview).Order().SequenceEqual(new[] { parent, deletedChild, restored, searchOnly }.Order()),
        "Cleanup preview missed deleted thread state or selected an archived thread.");

    WriteRollout(home, restored, archived: true);
    var result = await mcp.Tool("handoff_cleanup", new { thread_ids = new[] { parent, deletedChild, restored, searchOnly, restored } });
    Check(CleanupIds(result).Order().SequenceEqual(new[] { parent, deletedChild, searchOnly }.Order())
        && result.GetProperty("deleted").GetInt32() >= 3, "Cleanup must revalidate and delete only vanished thread state.");
    Check(result.GetProperty("skipped_thread_count").GetInt32() == 1, "Cleanup must count a surviving confirmed thread only once.");
    Check(File.Exists(archivePath) && File.Exists(forkPath), "Cleanup must not remove Codex rollout files.");
    foreach (string id in new[] { parent, deletedChild })
    {
        var note = await mcp.Tool("handoff_read", new { thread_id = id });
        Check(note.GetProperty("markdown").ValueKind == JsonValueKind.Null && !note.GetProperty("note_available").GetBoolean()
            && MemoryScalar(home, """
                SELECT (SELECT COUNT(*) FROM memory_revisions WHERE thread_id = $id)
                    + (SELECT COUNT(*) FROM topic_revisions WHERE thread_id = $id)
                    + (SELECT COUNT(*) FROM topic_fork_initializations WHERE thread_id = $id)
                    + (SELECT COUNT(*) FROM memory_reads WHERE thread_id = $id)
                    + (SELECT COUNT(*) FROM topic_reads WHERE thread_id = $id)
                """, id) == 0,
            "Cleanup did not purge a deleted thread's notes and read timestamp.");
    }
    await mcp.ExpectError("handoff_topics", new { thread_id = parent }, "thread_unavailable");
    var removedSelection = await mcp.Tool("handoff_list", new { selected_thread_id = parent });
    Check(!removedSelection.GetProperty("selected_available").GetBoolean(),
        "Refreshing must confirm that the cleaned-up main thread has no remaining note group.");
    var forkNote = await mcp.Tool("handoff_read", new { thread_id = fork });
    var forkTopic = await mcp.Tool("handoff_read", new { thread_id = fork, note_id = noteId });
    Check(forkNote.GetProperty("markdown").GetString() == snapshot
        && forkNote.GetProperty("updated_at").GetString() == snapshotUpdatedAt
        && forkNote.GetProperty("last_read_at").ValueKind == JsonValueKind.Null
        && forkTopic.GetProperty("body").GetString() == topicSnapshot
        && forkTopic.GetProperty("last_read_at").GetString() == forkReadAt,
        "Cleanup must leave the archived fork's initialized notes and topic self-read time intact.");

    // The original rollout of this fork did not exist until after source cleanup.
    string lateFork = NewId();
    WriteRollout(home, lateFork, forkedFrom: parent, timestamp: forkBirth);
    Check(!(await mcp.Tool("handoff_read", new { thread_id = lateFork })).GetProperty("note_available").GetBoolean()
        && (await mcp.Tool("handoff_topics", new { thread_id = lateFork })).GetProperty("items").GetArrayLength() == 0,
        "A late fork of a purged thread must initialize without the source notes.");
    string afterCleanup = NewId();
    WriteRollout(home, afterCleanup, forkedFrom: parent, timestamp: DateTime.UtcNow.ToString("O"));
    Check(!(await mcp.Tool("handoff_read", new { thread_id = afterCleanup })).GetProperty("note_available").GetBoolean()
        && (await mcp.Tool("handoff_topics", new { thread_id = afterCleanup })).GetProperty("items").GetArrayLength() == 0,
        "A fork born after cleanup must start without the cleaned source notes.");
    string unverifiedParent = NewId(), orphan = NewId();
    WriteRollout(home, orphan, forkedFrom: unverifiedParent, timestamp: forkBirth);
    await mcp.ExpectError("handoff_topics", new { thread_id = orphan }, "inheritance_unavailable");
    foreach (string id in new[] { archived, restored })
    {
        var note = await mcp.Tool("handoff_read", new { thread_id = id });
        Check(note.GetProperty("markdown").ValueKind == JsonValueKind.String, "Cleanup removed a surviving archived thread note.");
    }
    var retainedRead = (await mcp.Tool("handoff_read", new { thread_id = archived })).GetProperty("last_read_at");
    Check(retainedRead.GetString() == archivedRead.GetString(),
        "Cleanup must preserve the read timestamp for an archived thread.");
    Check(!CleanupIds(await mcp.Tool("handoff_cleanup")).Any(), "Cleanup left deleted rollout search entries behind.");

    string usageThread = NewId();
    Execute(MemoryDatabase(home), """
        CREATE TABLE IF NOT EXISTS usage_snapshots (
            thread_id TEXT NOT NULL, window_id TEXT NOT NULL, reported_at INTEGER NOT NULL, used_tokens INTEGER NOT NULL,
            PRIMARY KEY (thread_id, window_id)
        ) WITHOUT ROWID;
        INSERT INTO usage_snapshots VALUES ($thread, $window, 0, 25000);
        """, ("$thread", usageThread), ("$window", NewId()));
    Check(CleanupIds(await mcp.Tool("handoff_cleanup")).SequenceEqual([usageThread]),
        "A thread with only a usage baseline must appear in the cleanup preview.");
    await mcp.Tool("handoff_cleanup", new { thread_ids = new[] { usageThread } });
    Check(MemoryScalar(home, "SELECT COUNT(*) FROM usage_snapshots WHERE thread_id = $id", usageThread) == 0,
        "Confirmed cleanup must remove the deleted thread's usage baseline.");

    string legacyHookThread = NewId();
    Execute(MemoryDatabase(home), """
        CREATE TABLE IF NOT EXISTS hook_diagnostics (id INTEGER PRIMARY KEY, thread_id TEXT NOT NULL,
            timestamp_us INTEGER NOT NULL, event TEXT NOT NULL, window TEXT, details TEXT);
        INSERT INTO hook_diagnostics (thread_id, timestamp_us, event) VALUES ($thread, 0, 'legacy event');
        """, ("$thread", legacyHookThread));
    Check(CleanupIds(await mcp.Tool("handoff_cleanup")).SequenceEqual([legacyHookThread]),
        "Optional legacy hook rows must still appear in the cleanup preview for a deleted thread.");
    await mcp.Tool("handoff_cleanup", new { thread_ids = new[] { legacyHookThread } });
    Check(MemoryScalar(home, "SELECT COUNT(*) FROM hook_diagnostics WHERE thread_id = $id", legacyHookThread) == 0,
        "Confirmed cleanup must remove a deleted thread's legacy hook data when the table is present.");

    string lateRead = NewId();
    string lateReadRollout = WriteRollout(home, lateRead);
    const string lateReadNote = "Note retrieved before cleanup";
    await SaveNote(cli, home, lateRead, lateReadNote);
    File.Delete(lateReadRollout);
    string memoryPath = MemoryDatabase(home);
    using (var state = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = memoryPath, Pooling = false }.ToString()))
    {
        state.Open();
        using var transaction = state.BeginTransaction(deferred: false);
        using var reader = ChildProcess.Start(cli, home, ["memory", "read", "--note", "main"], lateRead);
        reader.StandardInput.Close();
        var stdout = new char[lateReadNote.Length];
        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int count = await reader.StandardOutput.ReadBlockAsync(stdout, readTimeout.Token);
        Check(count == stdout.Length && stdout.AsSpan().SequenceEqual(lateReadNote),
            "The note should be returned while the cleanup write transaction is open.");
        using var delete = state.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = """
            INSERT INTO cleared_threads (thread_id) VALUES ($id);
            DELETE FROM memory_revisions WHERE thread_id = $id;
            DELETE FROM topic_fork_initializations WHERE thread_id = $id;
            DELETE FROM memory_reads WHERE thread_id = $id;
            """;
        delete.Parameters.AddWithValue("$id", lateRead);
        delete.ExecuteNonQuery();
        transaction.Commit();
        await reader.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(reader.ExitCode == 0, "The completed read should still succeed after cleanup.");
    }
    Check(MemoryScalar(home, "SELECT COUNT(*) FROM memory_reads WHERE thread_id = $id", lateRead) == 0
        && !CleanupIds(await mcp.Tool("handoff_cleanup")).Contains(lateRead),
        "A completed read must not recreate metadata for a note removed by cleanup.");

    string attachedSource = NewId();
    string attachedSourcePath = WriteRollout(home, attachedSource, withMessage: true);
    await RunCli(cli, home, null, null,
        "search", "Cache this message", "--rollout", attachedSourcePath, "--since", "2026-01-01T00:00:00Z");
    File.Delete(attachedSourcePath);
    WriteRollout(home, NewId(), archived: true, forkedFrom: attachedSource, attached: true);
    string unresolvedSource = NewId();
    string unresolvedPath = WriteRollout(home, unresolvedSource);
    await SaveNote(cli, home, unresolvedSource, "A damaged fork header does not prevent cleanup");
    File.Delete(unresolvedPath);
    string damaged = WriteRollout(home, NewId(), archived: true, forkedFrom: unresolvedSource);
    File.WriteAllText(damaged, "incomplete header");
    var kept = await mcp.Tool("handoff_cleanup", new { thread_ids = new[] { attachedSource, unresolvedSource } });
    Check(CleanupIds(kept).SequenceEqual([unresolvedSource]) && kept.GetProperty("deleted").GetInt32() > 0
        && !kept.TryGetProperty("skipped_thread_count", out _)
        && kept.GetProperty("kept_thread_ids").EnumerateArray().Select(value => value.GetString()).SequenceEqual([attachedSource]),
        "Cleanup must protect a verified attachment source and tolerate unreadable ordinary fork relations.");
    await mcp.Finish();

}

static async Task VerifySearchOnlyCleanup(string home, string panel, string cli)
{
    string thread = NewId();
    string path = WriteRollout(home, thread, withMessage: true);
    CreateThreadIndex(home);
    await using var mcp = new McpClient(panel, home);
    using var indexed = JsonDocument.Parse(await RunCli(cli, home, null, null,
        "search", "Cache this message", "--rollout", path, "--since", "2026-01-01T00:00:00Z"));
    Check(indexed.RootElement.GetProperty("items").GetArrayLength() == 1 && !File.Exists(MemoryDatabase(home)),
        "The search-only fixture must have an index entry and no note database.");
    File.Delete(path);

    Check(CleanupIds(await mcp.Tool("handoff_cleanup")).SequenceEqual([thread]),
        "Cleanup preview must include a deleted thread with only a search index entry.");
    Check(CleanupIds(await mcp.Tool("handoff_cleanup", new { thread_ids = new[] { thread } })).SequenceEqual([thread])
        && !CleanupIds(await mcp.Tool("handoff_cleanup")).Any(),
        "Search-only cleanup must leave the thread absent from further previews.");
    WriteRollout(home, thread);
    await CheckClearedThreadRejectsTopicWrite(cli, home, thread);
    await mcp.Finish();
}

static string NewId() => Guid.NewGuid().ToString("D");

static string WriteRollout(string home, string id, bool archived = false, string? forkedFrom = null,
    string timestamp = "2026-01-01T00:00:00Z", object? source = null, bool withMessage = false, bool attached = false,
    int metadataPadding = 0)
{
    string directory = Path.Combine(home, archived ? "archived_sessions" : "sessions");
    Directory.CreateDirectory(directory);
    string path = Path.Combine(directory, $"rollout-2026-01-01T00-00-00-{id}.jsonl");
    Dictionary<string, object> payload = new() { ["id"] = id, ["timestamp"] = timestamp, ["source"] = source ?? "vscode" };
    if (forkedFrom is not null)
        payload["forked_from_id"] = forkedFrom;
    if (attached)
        payload["attached_thread"] = true;
    if (metadataPadding > 0)
        payload["base_instructions"] = new { text = new string('x', metadataPadding) };
    File.WriteAllText(path, JsonSerializer.Serialize(new { type = "session_meta", timestamp, payload }) + "\n");
    if (withMessage)
        File.AppendAllText(path, """
            {"type":"response_item","timestamp":"2026-01-01T12:00:00Z","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"Cache this message"}]}}
            """ + "\n");
    return path;
}

static string CreateThreadIndex(string home, string backfill = "complete")
{
    string database = Path.Combine(home, "state_5.sqlite");
    Execute(database, """
        CREATE TABLE threads (id TEXT PRIMARY KEY, rollout_path TEXT, name TEXT, title TEXT, preview TEXT,
            first_user_message TEXT, source TEXT NOT NULL DEFAULT 'vscode', thread_source TEXT, agent_nickname TEXT, agent_role TEXT, agent_path TEXT,
            archived INTEGER NOT NULL DEFAULT 0, attached_thread_parent_id TEXT, updated_at_ms INTEGER);
        CREATE TABLE backfill_state (id INTEGER PRIMARY KEY, status TEXT);
        INSERT INTO backfill_state VALUES (1, $backfill);
        CREATE TABLE thread_spawn_edges (parent_thread_id TEXT NOT NULL, child_thread_id TEXT PRIMARY KEY, status TEXT NOT NULL);
        """, ("$backfill", backfill));
    return database;
}

static void AddThread(string database, string id, string title, string? preview, bool archived, long updatedMs) =>
    Execute(database, "INSERT INTO threads (id, title, preview, archived, updated_at_ms) VALUES ($id, $title, $preview, $archived, $updated)",
        ("$id", id), ("$title", title), ("$preview", preview), ("$archived", archived), ("$updated", updatedMs));

static void Execute(string database, string sql, params (string Name, object? Value)[] inputs)
{
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var input in inputs)
        command.Parameters.AddWithValue(input.Name, input.Value ?? DBNull.Value);
    command.ExecuteNonQuery();
}

static IEnumerable<string?> ThreadIds(JsonElement page) =>
    page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("thread_id").GetString());

static IEnumerable<string?> CleanupIds(JsonElement result)
{
    Check(result.GetProperty("status").GetString() == "ok", $"Cleanup failed: {result}");
    return result.GetProperty("thread_ids").EnumerateArray().Select(item => item.GetString());
}

static Task SaveNote(string cli, string home, string id, string note) =>
    RunCli(cli, home, id, note, "memory", "write", "--note", "main");

static Task SaveTopic(string cli, string home, string id, string noteId, string description, string body) =>
    RunCli(cli, home, id, $"---\ndescription: {JsonSerializer.Serialize(description)}\n---\n{body}", "memory", "write", "--note", noteId);

static string MemoryDatabase(string home) =>
    Path.Combine(home, "state", "plugins", "thread-memory", "handoff.sqlite3");

static string NoteUpdatedAt(string home, string id)
{
    return DateTime.UnixEpoch.AddTicks(checked(MemoryScalar(home,
        "SELECT updated_us FROM memory_revisions WHERE thread_id = $id ORDER BY revision DESC LIMIT 1", id) * 10))
        .ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
}

static long MemoryScalar(string home, string sql, string id)
{
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = MemoryDatabase(home), Mode = SqliteOpenMode.ReadOnly, Pooling = false,
    }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$id", id);
    return command.ExecuteScalar() is long value ? value : throw new InvalidOperationException("Expected saved note data.");
}

static async Task<string> RunCli(string cli, string home, string? id, string? input, params string[] arguments)
{
    var (exitCode, stdout, stderr) = await InvokeCli(cli, home, id, input, arguments);
    Check(exitCode == 0 && stderr.Length == 0, $"CLI fixture command failed with exit {exitCode}: {stderr}");
    return stdout;
}

static async Task CheckClearedThreadRejectsTopicWrite(string cli, string home, string id)
{
    var (exitCode, stdout, stderr) = await InvokeCli(cli, home, id, "---\ndescription: Old rollout\n---\n\nStale note",
        "memory", "write", "--note", "stale");
    Check(exitCode == 1 && stdout.Length == 0 && stderr.StartsWith("Failed [not_found]: ", StringComparison.Ordinal),
        $"A reappearing rollout must leave a cleaned-up thread closed to new notes. CLI exit {exitCode}: {stderr}");
}

static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeCli(string cli, string home, string? id, string? input,
    params string[] arguments)
{
    using var process = ChildProcess.Start(cli, home, arguments, id);
    process.StandardInput.Write(input);
    process.StandardInput.Close();
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try
    {
        await process.WaitForExitAsync(timeout.Token);
    }
    finally
    {
        if (!process.HasExited)
            process.Kill(entireProcessTree: true);
    }
    return (process.ExitCode, await output, await error);
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("thread-memory-panel-").FullName;

    public void Dispose() => Directory.Delete(Path, recursive: true);
}

static class ChildProcess
{
    public static Process Start(string executable, string home, string[] arguments, string? thread = null,
        string? sqliteHome = null, string? workingDirectory = null)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        ProcessStartInfo info = new(executable)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
        };
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        if (workingDirectory is not null)
            info.WorkingDirectory = workingDirectory;
        info.Environment["CODEX_HOME"] = home;
        info.Environment["CODEX_SQLITE_HOME"] = sqliteHome ?? home;
        info.Environment.Remove("CODEX_THREAD_ID");
        info.Environment.Remove("CODEX_MCP_PROTOCOL_VERSION");
        if (thread is not null)
            info.Environment["CODEX_THREAD_ID"] = thread;
        return Process.Start(info) ?? throw new InvalidOperationException($"Could not start {executable}.");
    }
}

sealed class McpClient : IAsyncDisposable
{
    private readonly Process process;
    private readonly Task<string> errors;
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private int next;

    public McpClient(string panel, string home, string? sqliteHome = null, string? workingDirectory = null)
    {
        process = ChildProcess.Start(panel, home, [], sqliteHome: sqliteHome, workingDirectory: workingDirectory);
        errors = process.StandardError.ReadToEndAsync();
    }

    public async Task Notify(string method)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method }).AsMemory(), timeout.Token);
        await process.StandardInput.FlushAsync(timeout.Token);
    }

    public async Task<JsonElement> Request(string method, object? parameters = null)
    {
        int id = ++next;
        var request = new { jsonrpc = "2.0", id, method, @params = parameters ?? new object() };
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), timeout.Token);
        await process.StandardInput.FlushAsync(timeout.Token);
        string line = await process.StandardOutput.ReadLineAsync(timeout.Token)
            ?? throw new InvalidOperationException($"The MCP process exited without responding to {method}: {await errors}");
        var response = JsonSerializer.Deserialize<JsonElement>(line);
        if (!response.TryGetProperty("id", out var responseId) || responseId.GetInt32() != id
            || !response.TryGetProperty("result", out var result))
            throw new InvalidOperationException($"Unexpected MCP response to {method}: {line}");
        return result;
    }

    public async Task<JsonElement> Tool(string name, object? arguments = null)
    {
        var result = await Request("tools/call", new { name, arguments = arguments ?? new object() });
        return !result.TryGetProperty("isError", out _) && result.TryGetProperty("structuredContent", out var value)
            ? value : throw new InvalidOperationException($"MCP tool {name} failed: {result}");
    }

    public async Task ExpectError(string name, object arguments, string code)
    {
        var result = await Request("tools/call", new { name, arguments });
        if (!result.TryGetProperty("isError", out var error) || !error.GetBoolean()
            || result.GetProperty("structuredContent").GetProperty("code").GetString() != code)
            throw new InvalidOperationException($"Expected {code} from MCP tool {name}: {result}");
    }

    public async Task Finish()
    {
        process.StandardInput.Close();
        await process.WaitForExitAsync(timeout.Token);
        if (process.ExitCode != 0 || (await errors).Length != 0)
            throw new InvalidOperationException($"MCP process did not exit cleanly: {await errors}");
    }

    public async ValueTask DisposeAsync()
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        process.Dispose();
        timeout.Dispose();
    }
}
