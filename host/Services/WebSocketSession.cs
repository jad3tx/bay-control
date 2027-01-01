using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;

namespace BayControl.Host.Services;

public sealed class WebSocketHub(AppState state, CommandRouter router)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ConcurrentDictionary<Guid, ClientConnection> _clients = new();

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var id = Guid.NewGuid();
        var client = new ClientConnection(socket);
        _clients[id] = client;
        state.AddClient(id);

        try
        {
            client.Post(Serialize(router.BuildStatusPayload()));

            var buffer = new byte[8 * 1024];
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                var json = Encoding.UTF8.GetString(buffer, 0, result.Count);
                var cmdResult = router.Handle(json);
                client.Post(Serialize(new
                {
                    type = "result",
                    ok = cmdResult.Success,
                    message = cmdResult.Message
                }));

                // Broadcast fresh status after mutations. Pointer moves change nothing in it.
                if (cmdResult.Message != "moved")
                {
                    await BroadcastStatusAsync();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client gone.
        }
        catch (WebSocketException)
        {
            // Client gone.
        }
        finally
        {
            _clients.TryRemove(id, out _);
            state.RemoveClient(id);
            await client.StopAsync();
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }
            }
            catch
            {
                // ignore
            }
        }
    }

    public Task BroadcastStatusAsync() => BroadcastAsync(router.BuildStatusPayload());

    public Task BroadcastAsync(object payload)
    {
        var bytes = Serialize(payload);
        foreach (var client in _clients.Values)
        {
            client.Post(bytes);
        }

        return Task.CompletedTask;
    }

    private static byte[] Serialize(object payload) => JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
}

/// <summary>
/// Sends to one phone from its own queue, so a phone that is asleep or out of range
/// cannot hold up the others. A phone that accepts nothing for a while is dropped; it reconnects itself.
/// </summary>
public sealed class ClientConnection
{
    private readonly WebSocket _socket;
    private readonly TimeSpan _sendTimeout;
    private readonly Channel<byte[]> _queue;
    private readonly Task _pump;

    public ClientConnection(WebSocket socket, TimeSpan? sendTimeout = null)
    {
        _socket = socket;
        _sendTimeout = sendTimeout ?? TimeSpan.FromSeconds(10);
        _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        _pump = Task.Run(PumpAsync);
    }

    public void Post(byte[] message) => _queue.Writer.TryWrite(message);

    /// <summary>Flushes what is queued, or gives up when the send timeout passes.</summary>
    public Task StopAsync()
    {
        _queue.Writer.TryComplete();
        return _pump;
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var message in _queue.Reader.ReadAllAsync())
            {
                if (_socket.State != WebSocketState.Open)
                {
                    return;
                }

                using var timeout = new CancellationTokenSource(_sendTimeout);
                await _socket.SendAsync(message, WebSocketMessageType.Text, true, timeout.Token);
            }
        }
        catch
        {
            // Aborting also ends the receive loop, which removes this client.
            _socket.Abort();
        }
    }
}
