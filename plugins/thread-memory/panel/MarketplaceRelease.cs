using System.Text.Json;
using ThreadMemoryHook;
using Tomlyn;
using Tomlyn.Model;

namespace ThreadMemoryPanel;

internal static class MarketplaceRelease
{
    internal const string Marketplace = "jxx-codex-plugins";
    private const string Source = "https://github.com/jiangxiaoxu/jxx-codex-plugins.git";
    private const string Plugin = "thread-memory";

    internal static bool IsConfigured(string home) => Configuration(home) is not null;

    internal static string Checkout(string home) => Path.Combine(home, ".tmp", "marketplaces", Marketplace);

    internal static string Cache(string home, string version) =>
        Path.GetFullPath(Path.Combine(home, "plugins", "cache", Marketplace, Plugin, version));

    internal static string VersionAt(string directory)
    {
        var manifest = ReadJson(Path.Combine(directory, ".codex-plugin", "plugin.json"));
        if (!manifest.TryGetProperty("name", out var name) || name.GetString() != Plugin
            || !manifest.TryGetProperty("version", out var version) || version.GetString() is not string value
            || !Version.TryParse(value, out var parsed) || parsed.ToString() != value)
            throw new InvalidDataException("Missing Thread Memory version.");
        return value;
    }

    internal static bool IsInstalled(string home, string directory, string version) =>
        string.Equals(Cache(home, version), directory, StringComparison.OrdinalIgnoreCase);

    private static TomlTable? Configuration(string home)
    {
        try
        {
            if (SessionFiles.ReadConfig(home).TryGetValue("marketplaces", out var markets)
                && markets is TomlTable table && table.TryGetValue(Marketplace, out var entry)
                && entry is TomlTable config && config.TryGetValue("source_type", out var type) && Equals(type, "git")
                && config.TryGetValue("source", out var source) && Equals(source, Source))
                return config;
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or TomlException or InvalidOperationException)
        {
            return null;
        }
    }

    // Compare with Codex's local checkout. This does not authenticate the publisher.
    internal static bool Matches(string home, string pluginDirectory)
    {
        try
        {
            var installed = new DirectoryInfo(pluginDirectory);
            string root = Checkout(home);
            if (!IsInstalled(home, pluginDirectory, VersionAt(pluginDirectory)))
                return false;
            if (Configuration(home) is not { } config || !MatchesCheckout(root, config))
                return false;

            var market = ReadJson(Path.Combine(root, ".agents", "plugins", "marketplace.json"));
            if (market.GetProperty("name").GetString() != Marketplace)
                return false;
            var listing = market.GetProperty("plugins").EnumerateArray()
                .Single(item => item.GetProperty("name").GetString() == Plugin);
            var source = listing.GetProperty("source");
            if (source.GetProperty("source").GetString() != "local"
                || source.GetProperty("path").GetString() != "./plugins/thread-memory")
                return false;

            string release = Path.Combine(root, "plugins", Plugin);
            return VersionAt(release) == installed.Name && SameFiles(release, installed.FullName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or JsonException or InvalidOperationException or InvalidDataException or KeyNotFoundException)
        {
            return false;
        }
    }

    private static JsonElement ReadJson(string path) =>
        JsonElement.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { AllowDuplicateProperties = false });

    private static bool MatchesCheckout(string root, TomlTable config)
    {
        var metadata = ReadJson(Path.Combine(root, ".codex-marketplace-install.json"));
        config.TryGetValue("ref", out var reference);
        config.TryGetValue("sparse_paths", out var paths);
        var sparse = metadata.GetProperty("sparse_paths");
        if (metadata.GetProperty("source_type").GetString() != "git"
            || metadata.GetProperty("source").GetString() != Source
            || !Equals(reference, metadata.GetProperty("ref_name").GetString())
            || paths is not (null or TomlArray)
            || sparse.GetArrayLength() != ((paths as TomlArray)?.Count ?? 0))
            return false;
        if (paths is TomlArray configured)
            for (int i = 0; i < configured.Count; i++)
                if (!Equals(configured[i], sparse[i].GetString()))
                    return false;

        string? revision = metadata.GetProperty("revision").GetString();
        if (revision is not { Length: 40 or 64 } || !revision.All(char.IsAsciiHexDigit))
            return false;
        string git = Path.Combine(root, ".git");
        string head = File.ReadAllText(Path.Combine(git, "HEAD")).TrimEnd();
        if (!head.StartsWith("ref: refs/heads/", StringComparison.Ordinal))
            return head == revision;
        string branch = head[5..];
        foreach (string path in Directory.EnumerateFiles(Path.Combine(git, "refs", "heads"), "*", SearchOption.AllDirectories))
            if (Path.GetRelativePath(git, path).Replace('\\', '/') == branch)
                return File.ReadAllText(path).TrimEnd() == revision;
        return File.ReadLines(Path.Combine(git, "packed-refs")).Contains($"{revision} {branch}");
    }

    private static bool SameFiles(string release, string installed)
    {
        var remaining = Directory.EnumerateFiles(release, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(release, path)).ToHashSet(StringComparer.Ordinal);
        byte[] left = new byte[65536], right = new byte[65536];
        foreach (string path in Directory.EnumerateFiles(installed, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(installed, path);
            if (!remaining.Remove(relative))
                return false;
            using var expected = File.OpenRead(Path.Combine(release, relative));
            using var actual = File.OpenRead(path);
            if (expected.Length != actual.Length)
                return false;
            int count;
            while ((count = expected.Read(left)) > 0)
            {
                actual.ReadExactly(right.AsSpan(0, count));
                if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count)))
                    return false;
            }
        }
        return remaining.Count == 0;
    }
}
