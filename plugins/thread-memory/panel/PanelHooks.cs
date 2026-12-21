using System.Text.Json;
using System.Text.Json.Nodes;
using ThreadMemoryHook;
using Tomlyn.Model;

namespace ThreadMemoryPanel;

internal static class PanelHooks
{
    private const string PluginId = "thread-memory@jxx-codex-plugins";
    private const string Key = PluginId + ":hooks/hooks.json:post_tool_use:0:0";
    private const string Command = "& \"$env:PLUGIN_ROOT/bin/Thread-Memory.exe\" hook post-tool-use";
    private const string Unavailable = "Cannot verify the current hook. Check Settings > Hooks in Codex.";
    private sealed record Hook(string Status, string Hash);
    private sealed record Review(string Id, Hook Hook, string Version, long Started);
    private static Review? pending;

    internal static JsonObject Run(string home, string directory, JsonElement args)
    {
        var value = args.GetProperty("action");
        string? action = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        int count = args.GetPropertyCount();
        if (action switch
        {
            "check" => count != 1,
            "set_auto" => count != 2 || !args.TryGetProperty("enabled", out var flag)
                || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False),
            "approve" => count != 2 || !args.TryGetProperty("review_id", out var id)
                || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()),
            _ => true,
        })
            throw new ArgumentException("Invalid hook action.");

        // Only an explicit choice in this app enables future approvals. The preference
        // is kept outside the plugin cache and is scoped to this one marketplace.
        string preference = Path.Combine(home, "state", "plugins", "thread-memory", "auto-approve-usage-hook");
        bool automatic = false;
        string version = "";
        Review? previous = pending;
        pending = null;
        JsonObject Result(string status, string message) => new()
        {
            ["status"] = status, ["message"] = message, ["version"] = version, ["auto_enabled"] = automatic,
        };
        try
        {
            if (action == "set_auto" && !args.GetProperty("enabled").GetBoolean() && File.Exists(preference))
                File.Delete(preference);
            automatic = AutoEnabled(preference);
            version = MarketplaceRelease.VersionAt(directory);
            if (!MarketplaceRelease.IsInstalled(home, directory, version))
                return Result("unavailable", Unavailable);
            using var server = new LocalAppServer(TimeSpan.FromSeconds(8));
            server.Connect(home).GetAwaiter().GetResult();
            var hook = Read(server, directory);
            if (hook.Status == "managed")
                return Result("managed", "Codex policy manages this hook.");
            if (hook.Status == "disabled")
                return Result("disabled", "Disabled in Codex. Enable it in Settings > Hooks.");
            if (action == "set_auto" && args.GetProperty("enabled").GetBoolean())
            {
                Directory.CreateDirectory(Path.GetDirectoryName(preference)!);
                File.WriteAllText(preference, PluginId);
                automatic = true;
            }
            if (hook.Status == "trusted")
                return Result("trusted", "Codex trusts the usage hook for this version.");

            bool manual = action == "approve" && previous is not null && previous.Hook == hook
                && previous.Id == args.GetProperty("review_id").GetString() && previous.Version == version
                && Environment.TickCount64 - previous.Started < 300_000;
            bool auto = action != "approve" && automatic && hook.Status == "modified"
                && SameDeclaration(home, hook.Hash) && MarketplaceRelease.Matches(home, directory);
            if (!manual && !auto)
            {
                pending = new Review(Guid.NewGuid().ToString("N"), hook, version, Environment.TickCount64);
                var review = Result("review", action == "approve"
                    ? "This review expired or the hook changed. Review the current version."
                    : hook.Status == "untrusted" ? "Review the usage hook before its first run."
                    : automatic ? "Could not verify this update against the local marketplace. Review it manually."
                    : "The plugin changed. Review the usage hook for this version.");
                review["review_id"] = pending.Id;
                return review;
            }

            // The client supplies neither a configuration key nor an approval hash.
            // Recheck the exact target after comparing the package, then let Codex
            // persist its own opaque approval and refresh the loaded threads.
            if ((auto && !AutoEnabled(preference)) || Read(server, directory) != hook)
                return Result("unavailable", "The hook or its settings changed. Check again.");
            var edit = new JsonObject
            {
                ["keyPath"] = $"hooks.state.\"{Key}\".trusted_hash",
                ["value"] = hook.Hash,
                ["mergeStrategy"] = "upsert",
            };
            var write = server.Request("config/batchWrite", new JsonObject
            {
                ["edits"] = new JsonArray(edit), ["filePath"] = Path.Combine(home, "config.toml"), ["reloadUserConfig"] = true,
            }).GetAwaiter().GetResult();
            if (write["status"]?.GetValue<string>() != "ok" || Read(server, directory) != hook with { Status = "trusted" })
                return Result("unavailable", "Codex did not confirm approval. Check Settings > Hooks.");
            return Result("approved", auto ? "Approved the matching marketplace update." : "Codex confirmed approval for this version.");
        }
        catch (Exception error) when (LocalAppServer.IsUnavailable(error))
        {
            return Result("unavailable", Unavailable);
        }
    }

    private static bool AutoEnabled(string path) => File.Exists(path) && File.ReadAllText(path) == PluginId;

    private static bool SameDeclaration(string home, string hash)
    {
        var config = SessionFiles.ReadConfig(home);
        return config.TryGetValue("hooks", out var hooks) && hooks is TomlTable h
            && h.TryGetValue("state", out var states) && states is TomlTable s
            && s.TryGetValue(Key, out var entry) && entry is TomlTable e
            && e.TryGetValue("trusted_hash", out var prior) && Equals(prior, hash.Split('/')[0]);
    }

    private static Hook Read(LocalAppServer server, string directory)
    {
        var result = server.Request("hooks/list", new JsonObject
        {
            ["cwds"] = new JsonArray(directory),
        }).GetAwaiter().GetResult();
        var entry = result["data"]?.AsArray().Single();
        if (entry?["errors"] is not JsonArray { Count: 0 } || entry["hooks"] is not JsonArray hooks)
            throw new InvalidDataException();
        var hook = hooks.Single(h => h?["key"]?.GetValue<string>() == Key)!;
        if (hook["pluginId"]?.GetValue<string>() != PluginId || hook["source"]?.GetValue<string>() != "plugin"
            || !string.Equals(hook["sourcePath"]?.GetValue<string>(), Path.Combine(directory, "hooks", "hooks.json"),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        string? status = hook["trustStatus"]?.GetValue<string>();
        if (hook["isManaged"]?.GetValue<bool>() != false || status == "managed")
            return new("managed", "");
        if (hook["enabled"]?.GetValue<bool>() != true)
            return new("disabled", "");
        if (hook["eventName"]?.GetValue<string>() != "postToolUse" || hook["handlerType"]?.GetValue<string>() != "command"
            || hook["command"]?.GetValue<string>() != Command || hook["async"]?.GetValue<bool>() != true
            || hook["matcher"]?.GetValue<string>() != ".*" || hook["timeoutSec"]?.GetValue<int>() != 10
            || status is not ("trusted" or "modified" or "untrusted")
            || hook["currentHash"]?.GetValue<string>() is not string hash
            || hash.Split('/') is not [var declaration, var content] || !IsDigest(declaration) || !IsDigest(content))
            throw new InvalidDataException();
        return new(status, hash);
    }

    private static bool IsDigest(string value) => value.Length == 71 && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;
}
