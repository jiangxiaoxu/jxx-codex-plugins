using System.Text.Json.Nodes;

namespace ThreadMemoryPanel;

internal static class PanelUpdates
{
    internal static JsonObject Run(string home, string directory)
    {
        static JsonObject Result(string status, string message) => new() { ["status"] = status, ["message"] = message };
        const string market = MarketplaceRelease.Marketplace;
        try
        {
            string running = MarketplaceRelease.VersionAt(directory);
            if (!MarketplaceRelease.IsInstalled(home, directory, running) || !MarketplaceRelease.IsConfigured(home))
                return Result("unavailable", "This installation does not match the configured JXX Git marketplace.");

            using var server = new LocalAppServer(TimeSpan.FromSeconds(75));
            server.Connect(home).GetAwaiter().GetResult();
            var response = server.Request("marketplace/upgrade", new JsonObject
            {
                ["marketplaceName"] = market,
            }).GetAwaiter().GetResult();
            if (response["errors"] is not JsonArray errors || response["upgradedRoots"] is not JsonArray roots
                || response["selectedMarketplaces"] is not JsonArray { Count: 1 } selected
                || selected[0]?.GetValue<string>() != market)
                return Result("unavailable", "Codex could not confirm the marketplace update. Check Plugins in Codex.");
            if (errors.Count != 0)
                return Result("unavailable", roots.Count == 0
                    ? "The marketplace update failed. Check Plugins in Codex."
                    : "The marketplace changed, but Codex reported update errors. Check Plugins in Codex.");

            string available = MarketplaceRelease.VersionAt(Path.Combine(MarketplaceRelease.Checkout(home), "plugins", "thread-memory"));
            if (Version.Parse(available) > Version.Parse(running))
            {
                string target = MarketplaceRelease.Cache(home, available);
                if (Directory.Exists(target) && MarketplaceRelease.Matches(home, target))
                    return Result("updated", $"Thread Memory v{available} is installed. Reopen this panel to switch from v{running}.");
                return Result("pending", $"Thread Memory v{available} is available. Codex has not finished updating v{running}.");
            }
            if (running != available)
                return Result("unavailable", $"The panel is running v{running}. The marketplace lists v{available}.");
            if (!MarketplaceRelease.Matches(home, directory))
                return Result("unavailable", $"Could not verify the installed files for v{running}. Check Plugins in Codex.");
            return Result(roots.Count == 0 ? "current" : "updated",
                (roots.Count == 0 ? "" : "Marketplace updated. ") + $"Thread Memory v{running} is up to date.");
        }
        catch (Exception error) when (LocalAppServer.IsUnavailable(error))
        {
            return Result("unavailable", "Could not confirm the update. Reopen the panel or check Plugins in Codex.");
        }
    }
}
