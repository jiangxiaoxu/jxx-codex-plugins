using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ThreadTree;

internal sealed partial class Panel
{
    // Leave room for the RPC envelope and base64 expansion under the 8 MiB transport limit.
    private const int InlineBytes = 6 * 1024 * 1024;
    private const int ChunkBytes = 4 * 1024 * 1024;
    internal const int MaxSnapshotBytes = 128 * 1024 * 1024;
    private const int IdleLimitMs = 120_000;

    private sealed record Transfer(byte[] Data, int Offset, long LastUse);
    private readonly Dictionary<string, Transfer> transfers = new();

    // The stdio loop is the sole owner. No timer or database connection runs between requests.
    public void ExpireTransfers()
    {
        long now = Environment.TickCount64;
        foreach (var (token, transfer) in transfers)
            if (now - transfer.LastUse >= IdleLimitMs)
                transfers.Remove(token);
    }

    private JsonObject StartSnapshot(JsonObject data)
    {
        bool activity = data.ContainsKey("results");
        var bytes = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bytes, Program.Wire))
        {
            data.WriteTo(writer);
            writer.Flush();
            if (!activity && bytes.WrittenCount > MaxSnapshotBytes)
            {
                data["board"] = new JsonObject
                {
                    ["state"] = "tooLarge", ["channels"] = new JsonArray(), ["posts"] = new JsonArray(),
                };
                bytes.ResetWrittenCount();
                writer.Reset(bytes);
                data.WriteTo(writer);
            }
        }
        if (bytes.WrittenCount <= InlineBytes)
            return Message(activity ? $"Board activity for {data["results"]!.AsArray().Count} threads."
                : $"{data["roots"]!.AsArray().Count} threads, {data["agents"]!.AsArray().Count} subagents.", data);
        if (bytes.WrittenCount > MaxSnapshotBytes)
            return Message("The response exceeds the 128 MiB snapshot limit.", isError: true);
        if (transfers.Values.Sum(t => t.Data.Length) + bytes.WrittenCount > MaxSnapshotBytes)
            return Message("Other snapshots are still downloading. Refresh again in a moment.", isError: true);
        return Chunk(bytes.WrittenSpan.ToArray(), 0);
    }

    private JsonObject ContinueSnapshot(string token) =>
        transfers.Remove(token, out var transfer)
            ? Chunk(transfer.Data, transfer.Offset)
            : Message("This snapshot has expired. Refresh to load a new one.", isError: true);

    private JsonObject Chunk(byte[] data, int offset)
    {
        int length = Math.Min(data.Length - offset, ChunkBytes);
        string? token = null;
        if (offset + length < data.Length)
        {
            token = Guid.NewGuid().ToString("N");
            transfers.Add(token, new Transfer(data, offset + length, Environment.TickCount64));
        }
        return Message("Thread Tree snapshot fragment.", new JsonObject
        {
            ["chunk"] = Convert.ToBase64String(data, offset, length),
            ["continuation"] = token,
        });
    }
}
