using System.Net.WebSockets;
using BayControl.Host.Services;

namespace BayControl.Tests;

public class ClientConnectionTests
{
    [Fact]
    public async Task Stalled_phone_is_dropped_without_blocking_the_sender()
    {
        var socket = new StalledSocket();
        var client = new ClientConnection(socket, TimeSpan.FromMilliseconds(100));

        for (var i = 0; i < 500; i++)
        {
            client.Post([1]);
        }

        await client.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WebSocketState.Aborted, socket.State);
    }

    /// <summary>A socket whose sends never finish, like a phone that has gone to sleep.</summary>
    private sealed class StalledSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> b, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType t, bool end, CancellationToken ct) =>
            Task.Delay(Timeout.Infinite, ct);
    }
}
