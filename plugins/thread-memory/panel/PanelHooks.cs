using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ThreadMemoryHook;
using Tomlyn.Model;

namespace ThreadMemoryPanel;

internal static class PanelHooks
{
    private const string PluginId = "thread-memory@jxx-codex-plugins";
    private const string Key = PluginId + ":hooks/hooks.json:post_tool_use:0:0";
    // hooks/list omits some command settings (e.g. workspace roots and failure
    // policy). Check the whole declaration before granting automatic approval.
    private static readonly JsonElement ExpectedHooks = JsonElement.Parse("""
        { "hooks": { "PostToolUse": [{ "matcher": ".*", "hooks": [{
            "type": "command", "command": "& \"$env:PLUGIN_ROOT/bin/Thread-Memory.exe\" hook post-tool-use",
            "async": true, "timeout": 10
        }] }] } }
        """);
    private static readonly string Command = ExpectedHooks.GetProperty("hooks").GetProperty("PostToolUse")[0]
        .GetProperty("hooks")[0].GetProperty("command").GetString()!;
    private const string Unavailable = "Cannot verify the current hook. Check Settings > Hooks in Codex.";
    private static readonly int[] StartupRetryDelaysMs = [300, 900];
    private static readonly TimeSpan CheckBudget = TimeSpan.FromSeconds(8);
    private sealed class HookNotListedException : IOException { }
    private sealed record Hook(string Status, string Hash);
    private sealed record Review(string Id, Hook Hook, string Version, long Started);
    // Panels sharing one stdio connection may review the same hook independently.
    // Access is serialized by the per-home mutex below.
    private const int MaxPendingReviews = 64;
    private static readonly List<Review> Pending = [];

    internal static void CheckOnStartup(string home, string directory)
    {
        // No synthetic MCP tool request or stdout notification. The UI can always
        // request a fresh status, including after an unavailable daemon at startup.
        _ = Check(home, directory, startup: true, reviewId: null);
    }

    internal static JsonObject Run(string home, string directory, JsonElement args)
    {
        var value = args.GetProperty("action");
        string? action = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        int count = args.GetPropertyCount();
        if (action switch
        {
            "check" => count != 1,
            "approve" => count != 2 || !args.TryGetProperty("review_id", out var id)
                || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()),
            _ => true,
        })
            throw new ArgumentException("Invalid hook action.");

        return Check(home, directory, startup: false, action == "approve" ? args.GetProperty("review_id").GetString() : null);
    }

    private static JsonObject Check(string home, string directory, bool startup, string? reviewId)
    {
        string version = "";
        Hook? written = null;
        JsonObject Result(string status, string message) => new()
        {
            ["status"] = status, ["message"] = message, ["version"] = version,
        };
        try
        {
            version = MarketplaceRelease.VersionAt(directory);
            if (!MarketplaceRelease.IsInstalled(home, directory, version))
                return Result("unavailable", Unavailable);

            // Multiple stdio servers may initialize together. Keep at most one
            // approval in flight per Codex home, including manual panel checks.
            string instance = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)).ToUpperInvariant();
            string suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instance)));
            using var mutex = new Mutex(false, @"Local\ThreadMemory.UsageHook." + suffix);
            try
            {
                if (!mutex.WaitOne(startup ? 0 : 9000))
                    return Result("unavailable", "Another hook check is running. Check again.");
            }
            catch (AbandonedMutexException)
            {
                // The previous host exited during discovery. Re-read Codex's state.
            }
            try
            {
                return CheckLocked();
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch (Exception error) when (LocalAppServer.IsUnavailable(error))
        {
            return Result("unavailable", Unavailable);
        }

        JsonObject CheckLocked()
        {
            if (!startup)
                return Attempt(CheckBudget);

            // The mutex is thread-affine. Sleep only on this background worker,
            // keeping the input loop responsive and the entire retry sequence exclusive.
            long started = Stopwatch.GetTimestamp();
            for (int attempt = 0; ; attempt++)
            {
                if (!PluginEnabled(home))
                    return Result("disabled", "Thread Memory is not enabled.");
                var remaining = CheckBudget - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    return Result("unavailable", Unavailable);
                try
                {
                    return Attempt(remaining);
                }
                catch (Exception error) when (attempt < StartupRetryDelaysMs.Length
                    && (error is HookNotListedException || LocalAppServer.IsConnectionFailure(error)))
                {
                    int delay = StartupRetryDelaysMs[attempt];
                    if (Stopwatch.GetElapsedTime(started) + TimeSpan.FromMilliseconds(delay) >= CheckBudget)
                        return Result("unavailable", Unavailable);
                    Thread.Sleep(delay);
                }
            }
        }

        JsonObject Attempt(TimeSpan budget)
        {
            Review? previous = null;
            int index = reviewId is null ? -1 : Pending.FindIndex(r => r.Id == reviewId);
            if (index >= 0)
            {
                previous = Pending[index];
                Pending.RemoveAt(index);
            }
            using var server = new LocalAppServer(budget);
            server.Connect(home).GetAwaiter().GetResult();
            var hook = Read(server, directory);
            long now = Environment.TickCount64;
            bool Current(Review review) => review.Hook == hook && review.Version == version && now - review.Started < 300_000;
            Pending.RemoveAll(review => !Current(review));
            // A lost response does not tell us whether Codex committed the edit.
            // After dispatch, every subsequent connection is strictly read-only.
            if (written is not null)
                return hook == (written with { Status = "trusted" })
                    ? Result("approved", "Codex confirmed approval for this version.")
                    : Result("unavailable", "Codex did not confirm approval. Check Settings > Hooks.");
            if (hook.Status == "managed")
                return Result("managed", "Codex policy manages this hook.");
            if (hook.Status == "disabled")
                return Result("disabled", "Disabled in Codex. Enable it in Settings > Hooks.");
            if (hook.Status == "trusted")
                return Result("trusted", "Codex trusts the usage hook for this version.");

            bool manual = previous is not null && Current(previous);
            bool auto = reviewId is null && MayApprove(home, hook)
                && ExpectedDeclaration(directory) && MarketplaceRelease.Matches(home, directory);
            if (!manual && !auto)
            {
                if (startup)
                    return Result("review", "Review the current version in Thread Memory.");
                if (Pending.Count == MaxPendingReviews)
                    Pending.RemoveAt(0);
                var pending = new Review(Guid.NewGuid().ToString("N"), hook, version, Environment.TickCount64);
                Pending.Add(pending);
                var review = Result("review", reviewId is not null
                    ? "This review expired or the hook changed. Review the current version."
                    : "Could not verify this hook for automatic approval. Review it manually.");
                review["review_id"] = pending.Id;
                return review;
            }

            // The client supplies neither a configuration key nor an approval hash.
            // Recheck the exact target after comparing the package, then let Codex
            // persist its own opaque approval and refresh the loaded threads.
            if (Read(server, directory) != hook || (auto && !MayApprove(home, hook)))
            {
                Pending.Clear();
                return Result("unavailable", "The hook or its settings changed. Check again.");
            }
            var edit = new JsonObject
            {
                ["keyPath"] = $"hooks.state.\"{Key}\".trusted_hash",
                ["value"] = hook.Hash,
                ["mergeStrategy"] = "upsert",
            };
            written = hook;
            var write = server.Request("config/batchWrite", new JsonObject
            {
                ["edits"] = new JsonArray(edit), ["filePath"] = Path.Combine(home, "config.toml"), ["reloadUserConfig"] = true,
            }).GetAwaiter().GetResult();
            if (write["status"]?.GetValue<string>() != "ok" || Read(server, directory) != hook with { Status = "trusted" })
                return Result("unavailable", "Codex did not confirm approval. Check Settings > Hooks.");
            Pending.Clear();
            return Result("approved", auto ? "Approved the verified marketplace version." : "Codex confirmed approval for this version.");
        }
    }

    private static bool ExpectedDeclaration(string directory)
    {
        var hooks = JsonElement.Parse(File.ReadAllBytes(Path.Combine(directory, "hooks", "hooks.json")),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        return JsonElement.DeepEquals(hooks, ExpectedHooks);
    }

    private static bool PluginEnabled(string home) => PluginEnabled(SessionFiles.ReadConfig(home));

    private static bool PluginEnabled(TomlTable config) =>
        config.TryGetValue("plugins", out var plugins) && plugins is TomlTable table
        && table.TryGetValue(PluginId, out var entry) && entry is TomlTable plugin
        && plugin.TryGetValue("enabled", out var enabled) && enabled is true;

    private static bool MayApprove(string home, Hook hook)
    {
        var config = SessionFiles.ReadConfig(home);
        if (!PluginEnabled(config))
            return false;
        // A missing record is a first install only when Codex agrees. A modified
        // hook needs a matching declaration in the active user's config.
        var table = config;
        foreach (string field in new[] { "hooks", "state", Key })
        {
            if (!table.TryGetValue(field, out var value))
                return hook.Status == "untrusted";
            if (value is not TomlTable child)
                return false;
            table = child;
        }
        if (table.TryGetValue("enabled", out var enabled) && enabled is not true)
            return false;
        return table.TryGetValue("trusted_hash", out var prior)
            ? hook.Status == "modified" && Equals(prior, hook.Hash.Split('/')[0])
            : hook.Status == "untrusted";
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
        var hook = hooks.SingleOrDefault(h => h?["key"]?.GetValue<string>() == Key);
        if (hook is null)
        {
            if (hooks.Any(h => h?["pluginId"]?.GetValue<string>() == PluginId))
                throw new InvalidDataException("Unexpected hook key.");
            throw new HookNotListedException();
        }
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
            || hook["statusMessage"] is not null || hook["additionalContextLimit"] is not null
            || status is not ("trusted" or "modified" or "untrusted")
            || hook["currentHash"]?.GetValue<string>() is not string hash
            || hash.Split('/') is not [var declaration, var content] || !IsDigest(declaration) || !IsDigest(content))
            throw new InvalidDataException();
        return new(status, hash);
    }

    private static bool IsDigest(string value) => value.Length == 71 && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;
}
