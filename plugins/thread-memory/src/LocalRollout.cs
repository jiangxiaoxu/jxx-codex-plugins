using System.Text.Json;

namespace ThreadMemoryHook;

internal sealed record LocalRollout(string Path, string Owner, string Segment)
{
    internal bool IsOriginal => Owner == Segment;

    internal static IEnumerable<LocalRollout> Discover(string home, bool strictNames = true)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
        };
        foreach (string name in new[] { "sessions", "archived_sessions" })
        {
            string directory = System.IO.Path.Combine(home, name);
            try
            {
                File.GetAttributes(directory);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            foreach (string path in Directory.EnumerateFiles(directory, "rollout-*.jsonl*", options))
            {
                string filename = System.IO.Path.GetFileName(path);
                int suffixLength = filename.EndsWith(".jsonl.zst", StringComparison.Ordinal) ? 10 : 6;
                if (suffixLength == 6 && !filename.EndsWith(".jsonl", StringComparison.Ordinal))
                    continue;
                const int ownerStart = 28; // "rollout-YYYY-MM-DDTHH-MM-SS-"
                int stemLength = filename.Length - suffixLength;
                if (stemLength < ownerStart + 36 ||
                    !Guid.TryParseExact(filename.AsSpan(stemLength - 36, 36), "D", out var segment))
                    continue;
                var ownership = filename.AsSpan(ownerStart, stemLength - ownerStart);
                int separator = ownership.IndexOf('_');
                if (!Guid.TryParseExact(separator < 0 ? ownership : ownership[..separator], "D", out var owner))
                {
                    if (strictNames)
                        throw new InvalidDataException("A local rollout has an invalid owning thread UUID.");
                    continue;
                }
                yield return new(path, owner.ToString("D"), segment.ToString("D"));
            }
        }
    }

    internal JsonElement ReadHeader(Func<string, JsonElement>? readHeader = null)
    {
        var header = (readHeader ?? SessionFiles.ReadHeader)(Path);
        if (SessionFiles.String(header, "id") is not { Length: 36 } text ||
            !Guid.TryParseExact(text, "D", out var id) || id.ToString("D") != Owner)
            throw new InvalidDataException("A rollout header does not identify its owning thread.");
        return header;
    }
}
