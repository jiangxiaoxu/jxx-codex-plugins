using System.Buffers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ThreadMemoryPanel;

// Connect only to the existing local Codex daemon. A separate stdio server would
// reload its own threads rather than the threads open in Desktop.
internal sealed class LocalAppServer : IDisposable
{
    private readonly ClientWebSocket client = new();
    private readonly CancellationTokenSource timeout;
    private int nextId;

    internal LocalAppServer(TimeSpan budget) => timeout = new(budget);

    internal async Task Connect(string home)
    {
        var endpoint = new UnixDomainSocketEndPoint(Path.Combine(home, "app-server-control", "app-server-control.sock"));
        using var transport = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(endpoint, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        });
        await client.ConnectAsync(new Uri("ws://localhost/"), transport, timeout.Token);
        var server = await Request("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "thread_memory_panel", ["version"] = "1" },
        });
        if (!string.Equals(server["codexHome"]?.GetValue<string>(), home, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Codex home mismatch.");
        await Send(new JsonObject { ["method"] = "initialized" });
    }

    internal async Task<JsonObject> Request(string method, JsonObject parameters)
    {
        int id = ++nextId;
        await Send(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters });
        var bytes = new ArrayBufferWriter<byte>();
        while (true)
        {
            bytes.Clear();
            ValueWebSocketReceiveResult part;
            do
            {
                part = await client.ReceiveAsync(bytes.GetMemory(8192), timeout.Token);
                if (part.MessageType == WebSocketMessageType.Close)
                    throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
                if (part.MessageType != WebSocketMessageType.Text || bytes.WrittenCount + part.Count > 4 * 1024 * 1024)
                    throw new InvalidDataException("Unexpected Codex response.");
                bytes.Advance(part.Count);
            } while (!part.EndOfMessage);

            var message = JsonNode.Parse(bytes.WrittenSpan)?.AsObject();
            if (message?["method"] is not null || message?["id"]?.GetValue<int>() != id)
                continue;
            return message["result"] as JsonObject ?? throw new InvalidDataException("Codex rejected the request.");
        }
    }

    private async Task Send(JsonObject message)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bytes))
            message.WriteTo(writer);
        await client.SendAsync(bytes.WrittenMemory, WebSocketMessageType.Text, true, timeout.Token);
    }

    internal static bool IsConnectionFailure(Exception error) =>
        error is WebSocketException or SocketException or HttpRequestException or OperationCanceledException;

    internal static bool IsUnavailable(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or InvalidOperationException or ArgumentException or NotSupportedException or Tomlyn.TomlException
            || IsConnectionFailure(error);

    public void Dispose()
    {
        client.Dispose();
        timeout.Dispose();
    }
}
