using System.Security.Cryptography;
using System.Text;

internal static class LegacyReference
{
    // The 0.1.86 wire format, generated from the fixture independently of the CLI under test.
    internal static string Create(string canonicalPath, int line, string kind, string? cwd = null,
        int? index = null, int? start = null, int? end = null)
    {
        byte[] raw = File.ReadAllBytes(canonicalPath);
        int offset = 0;
        for (int current = 1; current < line; current++)
            offset = Array.IndexOf(raw, (byte)'\n', offset) + 1;
        int terminator = Array.IndexOf(raw, (byte)'\n', offset);
        ReadOnlySpan<byte> row = raw.AsSpan(offset, terminator - offset);
        if (row.EndsWith("\r"u8))
            row = row[..^1];

        byte[] digest = SHA256.HashData(row);
        if (cwd is not null)
            digest = SHA256.HashData([.. digest, .. Encoding.UTF8.GetBytes(cwd)]);
        string segment = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPath.ToLowerInvariant())))[..16];
        string token = FormattableString.Invariant($"r1:{segment}:{line:x}:{offset:x}:{Convert.ToHexStringLower(digest.AsSpan(0, 12))}:{kind}");
        if (index is int field)
            token += FormattableString.Invariant($":{field}");
        if (start is int first && end is int last)
            token += FormattableString.Invariant($":{first}:{last}");
        return token;
    }

    internal static bool IsCompact(string token, int maximumLength) =>
        token.StartsWith("r2_", StringComparison.Ordinal) && token.Length is > 3 && token.Length <= maximumLength &&
        !token.AsSpan(3).ContainsAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");
}
