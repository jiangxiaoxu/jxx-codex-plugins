using System.Buffers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ThreadErrorRecovery;

// One outstanding request at a time. Notifications interleaved with replies
// are applied by the watcher after it commits the outcome of the request.
internal sealed class WatcherConnection : IAsyncDisposable
{
    internal sealed class Rejected(string method) : Exception($"Codex rejected {method}.");

    private readonly ClientWebSocket client = new();
    private readonly Queue<JsonObject> notifications = new();
    private Task<JsonObject>? reading;
    private int nextId;
    internal long Started { get; private set; }

    internal async Task ConnectAsync(string home, CancellationToken stop)
    {
        Started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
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
        await client.ConnectAsync(new Uri("ws://localhost/rpc"), transport, timeout.Token);
        var server = await ExchangeAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "thread_error_recovery", ["version"] = "1" },
            ["capabilities"] = new JsonObject { ["experimentalApi"] = true },
        }, timeout.Token);
        if (!string.Equals(server["codexHome"]?.GetValue<string>(), home, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Codex home mismatch.");
        await SendAsync(new JsonObject { ["method"] = "initialized" }, timeout.Token);
    }

    internal async Task<JsonObject> RequestAsync(string method, JsonObject parameters, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        return await ExchangeAsync(method, parameters, timeout.Token);
    }

    private async Task<JsonObject> ExchangeAsync(string method, JsonObject parameters, CancellationToken token)
    {
        int id = ++nextId;
        await SendAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }, token);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            reading ??= ReceiveAsync();
            var message = await reading.WaitAsync(token);
            reading = null;
            if (message["id"] is null)
            {
                if (notifications.Count >= 256)
                    throw new InvalidDataException("Codex notification queue overflow.");
                notifications.Enqueue(message);
                continue;
            }
            if (message["id"] is not JsonValue value || !value.TryGetValue<int>(out int response) || response != id)
                continue;
            if (message["error"] is not null)
                throw new Rejected(method);
            return message["result"] as JsonObject ?? throw new InvalidDataException("Invalid Codex result.");
        }
    }

    internal void Drain(Action<JsonObject> observe)
    {
        while (notifications.TryDequeue(out var message))
            observe(message);
    }

    internal async Task PollAsync(TimeSpan wait, CancellationToken stop, Action<JsonObject> observe)
    {
        // Cancel only the wait. Cancelling ReceiveAsync would abort the socket
        // and discard any partial frame when the next scheduled check is due.
        reading ??= ReceiveAsync();
        JsonObject message;
        try { message = await reading.WaitAsync(wait, stop); }
        catch (TimeoutException) { return; }
        reading = null;
        if (message["id"] is null)
            observe(message);
    }

    private async Task<JsonObject> ReceiveAsync()
    {
        var bytes = new ArrayBufferWriter<byte>();
        while (true)
        {
            bytes.Clear();
            ValueWebSocketReceiveResult part;
            do
            {
                part = await client.ReceiveAsync(bytes.GetMemory(8192), CancellationToken.None);
                if (part.MessageType == WebSocketMessageType.Close)
                    throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
                if (part.MessageType != WebSocketMessageType.Text || bytes.WrittenCount + part.Count > 64 * 1024 * 1024)
                    throw new InvalidDataException("Unexpected Codex response.");
                bytes.Advance(part.Count);
            } while (!part.EndOfMessage);

            if (JsonNode.Parse(bytes.WrittenSpan) is not JsonObject message)
                throw new InvalidDataException("Invalid Codex message.");
            if (message["id"] is not null ? message["method"] is null :
                message["method"]?.GetValue<string>() is "thread/status/changed" or "turn/completed")
                return message;
        }
    }

    private async Task SendAsync(JsonObject message, CancellationToken token)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bytes))
            message.WriteTo(writer);
        await client.SendAsync(bytes.WrittenMemory, WebSocketMessageType.Text, true, token);
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        if (reading is not null)
            await ((Task)reading).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
