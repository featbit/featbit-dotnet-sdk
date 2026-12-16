using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

using FeatBit.Sdk.Server.Options;
using Moq;

namespace FeatBit.Sdk.Server.Transport;

[Collection(nameof(TestApp))]
public class WebSocketsTransportTests
{
    private readonly TestApp _app;

    public WebSocketsTransportTests(TestApp app)
    {
        _app = app;
    }

    [Fact]
    public async Task StartAndStopAsync()
    {
        var options = new FbOptionsBuilder().Build();
        var transport = _app.CreateWebSocketTransport(options);
        var uri = _app.GetWsUri("echo");

        await transport.StartAsync(uri);

        Assert.Equal(WebSocketState.Open, transport.State);

        await Task.Delay(100);

        await transport.StopAsync();
        Assert.Equal(WebSocketState.Closed, transport.State);
    }

    [Fact]
    public async Task SendReceiveAsync()
    {
        var options = new FbOptionsBuilder().Build();
        var transport = _app.CreateWebSocketTransport(options);
        var uri = _app.GetWsUri("echo");

        await transport.StartAsync(uri);

        var sent = Encoding.UTF8.GetBytes("hello world");
        await transport.SendAsync(sent);

        var result = await transport.Input.ReadAsync();

        Assert.False(result.IsCanceled);
        Assert.False(result.IsCompleted);
        Assert.False(result.Buffer.IsEmpty);
        Assert.True(result.Buffer.IsSingleSegment);

        var received = result.Buffer.FirstSpan.ToArray();

        // received message should end with an RecordSeparator
        Assert.Equal(TextMessageFormatter.RecordSeparator, received.Last());

        var receivedContent = received.SkipLast(1);
        Assert.Equal(sent, receivedContent);

        await transport.StopAsync();
    }

    [Fact]
    public async Task SendAsyncPreservesMessageBoundariesWhenMessagesAccumulate()
    {
        var socket = new Mock<WebSocket>();
        socket.SetupGet(ws => ws.State).Returns(WebSocketState.Open);
        socket.Setup(ws => ws.ReceiveAsync(It.IsAny<Memory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Memory<byte> _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            });
        socket.Setup(ws => ws.CloseAsync(It.IsAny<WebSocketCloseStatus>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var sent = Channel.CreateUnbounded<(string Payload, WebSocketMessageType Type, bool EndOfMessage)>();
        var resumeSending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        socket.Setup(ws => ws.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<WebSocketMessageType>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((ReadOnlyMemory<byte> payload, WebSocketMessageType type, bool endOfMessage, CancellationToken ct) =>
            {
                sent.Writer.TryWrite((Encoding.UTF8.GetString(payload.Span), type, endOfMessage));
                return new ValueTask(resumeSending.Task.WaitAsync(ct));
            });

        var transport = new WebSocketTransport(new FbOptionsBuilder().Build(),
            webSocketFactory: (_, _) => Task.FromResult(socket.Object));
        await transport.StartAsync(_app.GetWsUri("echo"));

        const string ping = "{\"messageType\":\"ping\",\"data\":{}}";
        const string dataSync = "{\"messageType\":\"data-sync\",\"data\":{\"timestamp\":0}}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await transport.SendAsync(Encoding.UTF8.GetBytes(ping), timeout.Token);
            Assert.Equal((ping, WebSocketMessageType.Text, true), await sent.Reader.ReadAsync(timeout.Token));

            // Both payloads accumulate while the first socket send is blocked.
            await transport.SendAsync(Encoding.UTF8.GetBytes(ping), timeout.Token);
            await transport.SendAsync(Encoding.UTF8.GetBytes(dataSync), timeout.Token);
            resumeSending.SetResult();

            Assert.Equal((ping, WebSocketMessageType.Text, true), await sent.Reader.ReadAsync(timeout.Token));
            Assert.Equal((dataSync, WebSocketMessageType.Text, true), await sent.Reader.ReadAsync(timeout.Token));
        }
        finally
        {
            resumeSending.TrySetResult();
            await transport.StopAsync();
        }
    }

    [Fact]
    public async Task StartAsyncShouldThrowTimeoutExceptionWhenConnectTimesOut()
    {
        var options = new FbOptionsBuilder()
            .ConnectTimeout(TimeSpan.FromTicks(1))
            .Build();
        var transport = new WebSocketTransport(options);
        var uri = _app.GetWsUri("echo");

        await Assert.ThrowsAsync<TimeoutException>(() => transport.StartAsync(uri));
    }
}
