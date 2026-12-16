using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using FeatBit.Sdk.Server.Options;

namespace FeatBit.Sdk.Server.Transport;

[Collection(nameof(TestApp))]
public class FbWebSocketTests
{
    private readonly TestApp _app;

    public FbWebSocketTests(TestApp app)
    {
        _app = app;
    }

    [Theory]
    [InlineData("wss://example.com/featbit")]
    [InlineData("wss://example.com/featbit/")]
    public async Task PreservesStreamingUriPathPrefix(string baseUri)
    {
        var options = new FbOptionsBuilder("secret").Streaming(new Uri(baseUri)).Build();
        Uri requestUri = null;
        var connectionFailure = new WebSocketException();
        var fbWebSocket = new FbWebSocket(options, op => new WebSocketTransport(op, webSocketFactory: (uri, _) =>
        {
            requestUri = uri;
            return Task.FromException<WebSocket>(connectionFailure);
        }));

        var exception = await Assert.ThrowsAsync<WebSocketException>(
            () => fbWebSocket.ConnectAsync(isReconnecting: true));

        Assert.Same(connectionFailure, exception);
        Assert.Equal("/featbit/streaming", requestUri.AbsolutePath);
        Assert.StartsWith("?type=server&token=", requestUri.Query);
    }

    [Fact]
    public async Task TestOnConnected()
    {
        var fbWebSocket = _app.CreateFbWebSocket("echo");

        var onConnectedCalled = false;

        fbWebSocket.OnConnected += () =>
        {
            onConnectedCalled = true;
            return Task.CompletedTask;
        };

        await fbWebSocket.ConnectAsync();
        Assert.True(onConnectedCalled);
    }

    [Fact]
    public async Task AbortConnectionForAnEarlierConnectionIsIgnored()
    {
        var fbWebSocket = _app.CreateFbWebSocket("echo");

        var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fbWebSocket.OnReconnecting += _ =>
        {
            reconnecting.TrySetResult();
            return Task.CompletedTask;
        };

        var echoed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fbWebSocket.OnReceived += _ =>
        {
            echoed.TrySetResult();
            return Task.CompletedTask;
        };

        try
        {
            await fbWebSocket.ConnectAsync();
            var current = fbWebSocket.ConnectionId;

            // a timer started for a previous connection fires late
            fbWebSocket.AbortConnection(new TimeoutException("stale"), current - 1);

            // Observed boundary instead of a sleep: an abort cancels the receive loop synchronously, so if this
            // one had been applied, the echo sent afterwards could not be received on this connection.
            await fbWebSocket.SendAsync(Encoding.UTF8.GetBytes("probe"));
            await echoed.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(reconnecting.Task.IsCompleted);
            Assert.Equal(current, fbWebSocket.ConnectionId);

            // the same request for the current connection does replace it
            fbWebSocket.AbortConnection(new TimeoutException("current"), current);
            await reconnecting.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await fbWebSocket.CloseAsync();
        }
    }

    [Fact]
    public async Task TestConnectError()
    {
        var fbWebSocket = _app.CreateFbWebSocket(
            "echo",
            builder => builder.Streaming(new Uri("ws://localhost/not-found"))
        );

        Exception connectException = null;
        try
        {
            await fbWebSocket.ConnectAsync();
        }
        catch (Exception ex)
        {
            connectException = ex;
        }

        Assert.NotNull(connectException);
    }

    [Fact]
    public async Task TestOnReceived()
    {
        var fbWebSocket = _app.CreateFbWebSocket("echo");

        var send = Encoding.UTF8.GetBytes("hello world");

        var tcs = new TaskCompletionSource();
        var receiveTask = tcs.Task;

        var received = Array.Empty<byte>();
        fbWebSocket.OnReceived += bytes =>
        {
            received = bytes.ToArray();
            tcs.SetResult();
            return Task.CompletedTask;
        };

        await fbWebSocket.ConnectAsync();
        await fbWebSocket.SendAsync(send);

        await receiveTask.WaitAsync(TimeSpan.FromMilliseconds(1000));

        Assert.Equal(send, received);
    }

    [Fact]
    public async Task TestOnClosed_ClientInitiated()
    {
        var fbWebSocket = _app.CreateFbWebSocket("echo");

        var onClosedCalled = false;
        fbWebSocket.OnClosed += (exception, closeStatus, closeDescription, closeMessage) =>
        {
            Assert.Null(exception);
            Assert.Equal(WebSocketCloseStatus.NormalClosure, closeStatus);
            Assert.Equal(string.Empty, closeDescription);
            Assert.Equal(string.Empty, closeMessage);

            onClosedCalled = true;
            return Task.CompletedTask;
        };

        await fbWebSocket.ConnectAsync();
        await fbWebSocket.CloseAsync();

        Assert.True(onClosedCalled);
    }

    [Fact]
    public async Task TestOnClosed_ServerRejectedConnection()
    {
        var fbWebSocket = _app.CreateFbWebSocket("close-with-4003");

        var tcs = new TaskCompletionSource();
        var onClosedTask = tcs.Task;
        fbWebSocket.OnClosed += (exception, closeStatus, closeDescription, closeMessage) =>
        {
            Assert.Null(exception);
            Assert.Equal((WebSocketCloseStatus)4003, closeStatus);
            Assert.Equal("invalid request, close by server", closeDescription);
            Assert.Equal(string.Empty, closeMessage);

            tcs.SetResult();
            return Task.CompletedTask;
        };

        await fbWebSocket.ConnectAsync();
        await onClosedTask.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(WebSocketCloseStatus.NormalClosure)]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable)]
    [InlineData(WebSocketCloseStatus.InternalServerError)]
    public void ShouldReconnectWhenNotStopped(WebSocketCloseStatus? closeStatus)
    {
        Assert.True(FbWebSocket.ShouldReconnect(closeStatus, stopRequested: false));
    }

    [Fact]
    public void ShouldNotReconnectWhenStopped()
    {
        Assert.False(FbWebSocket.ShouldReconnect(WebSocketCloseStatus.NormalClosure, stopRequested: true));
    }

    [Fact]
    public void ShouldNotReconnectWhenServerRejectsConnection()
    {
        Assert.False(FbWebSocket.ShouldReconnect(
            FbWebSocket.ServerRejectedCloseStatus,
            stopRequested: false
        ));
    }

    [Fact]
    public void ShouldReconnectWhenServerRejectsAfterConnectionWasHealthy()
    {
        Assert.True(FbWebSocket.ShouldReconnect(
            FbWebSocket.ServerRejectedCloseStatus,
            stopRequested: false,
            hasBeenHealthy: true
        ));
    }

    [Fact]
    public void ShouldNotReconnectWhenStoppedEvenIfHealthyBefore()
    {
        Assert.False(FbWebSocket.ShouldReconnect(
            FbWebSocket.ServerRejectedCloseStatus,
            stopRequested: true,
            hasBeenHealthy: true
        ));
    }

    [Fact]
    public async Task TestOnKeepAlive()
    {
        var fbWebSocket = _app.CreateFbWebSocket(
            "echo",
            builder => builder.KeepAliveInterval(TimeSpan.FromMilliseconds(50))
        );

        var keepAliveTimes = 0;
        fbWebSocket.OnKeepAlive += () =>
        {
            keepAliveTimes++;
            return Task.CompletedTask;
        };

        await fbWebSocket.ConnectAsync();
        await Task.Delay(130);

        Assert.Equal(2, keepAliveTimes);
    }

    [Fact]
    public async Task TestReconnectOnConnectError()
    {
        var fbWebSocket = _app.CreateFbWebSocket(
            "echo",
            builder => builder.Streaming(new Uri("ws://localhost/not-found"))
        );

        var tcs = new TaskCompletionSource();
        var reconnectingTask = tcs.Task;
        var onReconnectingCalled = false;
        fbWebSocket.OnReconnecting += closeException =>
        {
            // we never connected, so closeException should be null
            Assert.Null(closeException);
            onReconnectingCalled = true;
            tcs.SetResult();
            return Task.CompletedTask;
        };

        try
        {
            await fbWebSocket.ConnectAsync();
        }
        catch (Exception ex)
        {
            // connect error happened since the streaming url is not valid
            Assert.NotNull(ex);
        }

        await reconnectingTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(onReconnectingCalled);
    }

    [Fact]
    public async Task TestReconnectOnUnexpectedClose()
    {
        var fbWebSocket = _app.CreateFbWebSocket("close-unexpectedly");

        var onReconnectingCalled = false;
        fbWebSocket.OnReconnecting += ex =>
        {
            Assert.Null(ex);
            onReconnectingCalled = true;
            return Task.CompletedTask;
        };

        var tcs = new TaskCompletionSource();
        var reconnectTask = tcs.Task;
        var onReconnectedCalled = false;
        fbWebSocket.OnReconnected += () =>
        {
            onReconnectedCalled = true;

            tcs.SetResult();
            return Task.CompletedTask;
        };

        await fbWebSocket.ConnectAsync();
        await reconnectTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(onReconnectingCalled);
        Assert.True(onReconnectedCalled);
    }

    [Fact]
    public async Task TestReconnectOnNormalClose()
    {
        var fbWebSocket = _app.CreateFbWebSocket("close-normally");
        var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        fbWebSocket.OnReconnecting += _ =>
        {
            reconnecting.TrySetResult();
            return Task.CompletedTask;
        };

        try
        {
            await fbWebSocket.ConnectAsync();
            await reconnecting.Task.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            await fbWebSocket.CloseAsync();
        }
    }

    [Fact]
    public async Task CloseAsyncDuringAnImmediateReconnectNeverThrows()
    {
        // The server closes every connection and the client reconnects immediately, so CloseAsync regularly lands
        // while a replacement transport has been created but not started yet. Repeat to cover that window.
        for (var i = 0; i < 200; i++)
        {
            var fbWebSocket = _app.CreateFbWebSocket(
                "close-normally",
                builder => builder.ReconnectRetryDelays([TimeSpan.Zero])
            );
            var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fbWebSocket.OnReconnecting += _ =>
            {
                reconnecting.TrySetResult();
                return Task.CompletedTask;
            };

            Task close = null;
            try
            {
                await fbWebSocket.ConnectAsync();
                await reconnecting.Task.WaitAsync(TimeSpan.FromSeconds(1));

                close = fbWebSocket.CloseAsync();
                var finished = await Task.WhenAny(close, Task.Delay(TimeSpan.FromSeconds(5))) == close;
                Assert.True(finished, $"CloseAsync hung on iteration {i}");
                await close; // rethrows if CloseAsync failed
            }
            finally
            {
                // never leave a zero-delay reconnect loop running against the shared test server
                if (close == null)
                {
                    await fbWebSocket.CloseAsync();
                }
            }
        }
    }

    [Fact]
    public async Task CanStopFbWebSocketWhenReconnecting()
    {
        var fbWebSocket = _app.CreateFbWebSocket(
            "close-unexpectedly",
            // set reconnect delay as 1s
            builder => builder.ReconnectRetryDelays([TimeSpan.FromSeconds(1)])
        );

        var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fbWebSocket.OnReconnecting += _ =>
        {
            reconnecting.TrySetResult();
            return Task.CompletedTask;
        };

        var tcs = new TaskCompletionSource();
        var onClosedTask = tcs.Task;
        fbWebSocket.OnClosed += (exception, closeStatus, closeDescription, closeMessage) =>
        {
            Assert.Null(exception);
            Assert.Equal(WebSocketCloseStatus.EndpointUnavailable, closeStatus);
            Assert.Equal("server going down", closeDescription);
            Assert.Equal("FbWebSocket stopped during reconnect delay. Done reconnecting.", closeMessage);

            tcs.SetResult();
            return Task.CompletedTask;
        };

        await fbWebSocket.ConnectAsync();
        await reconnecting.Task.WaitAsync(TimeSpan.FromSeconds(1));
        // OnReconnecting is raised immediately before the retry delay. Give the reconnect task
        // enough time to enter that 1-second delay before stopping it.
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        await fbWebSocket.CloseAsync();

        await onClosedTask.WaitAsync(TimeSpan.FromSeconds(1));
    }
}
