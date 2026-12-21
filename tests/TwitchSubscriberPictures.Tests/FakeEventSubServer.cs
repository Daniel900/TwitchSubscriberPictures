using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TwitchSubscriberPictures.Tests;

/// <summary>Minimal EventSub WebSocket server: sends a welcome message per connection.</summary>
public sealed class FakeEventSubServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly List<WebSocket> _sockets = new();

    public FakeEventSubServer()
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        _listener.Prefixes.Add($"http://localhost:{Port}/");
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public int Port { get; }

    /// <summary>When false, the server never reads, so it never answers a close.</summary>
    public bool AnswersClose { get; init; } = true;

    public Uri Uri => new($"ws://localhost:{Port}/ws");

    public int ConnectionCount
    {
        get
        {
            lock (_sockets)
            {
                return _sockets.Count;
            }
        }
    }

    public async Task DropCurrentAsync()
    {
        await Current().CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "drop", CancellationToken.None);
    }

    public Task SendAsync(string type, string payload)
        => SendAsync(Current(), type, payload);

    public void Dispose()
    {
        _listener.Close();
    }

    private WebSocket Current()
    {
        lock (_sockets)
        {
            return _sockets[^1];
        }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var context = await _listener.GetContextAsync();
                var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                int number;
                lock (_sockets)
                {
                    _sockets.Add(socket);
                    number = _sockets.Count;
                }

                await SendAsync(
                    socket,
                    "session_welcome",
                    $$$"""{"session":{"id":"session-{{{number}}}","status":"connected","connected_at":"2024-01-01T00:00:00Z","keepalive_timeout_seconds":600,"reconnect_url":null}}""");

                if (AnswersClose)
                {
                    _ = ReadLoopAsync(socket);
                }
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
            // The server was disposed.
        }
    }

    private static async Task ReadLoopAsync(WebSocket socket)
    {
        try
        {
            var buffer = new byte[4096];
            while ((await socket.ReceiveAsync(buffer, CancellationToken.None)).MessageType != WebSocketMessageType.Close)
            {
            }

            if (socket.State == WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or HttpListenerException)
        {
            // The connection is gone.
        }
    }

    private static Task SendAsync(WebSocket socket, string type, string payload)
    {
        var metadata =
            $$$"""{"message_id":"{{{Guid.NewGuid()}}}","message_type":"{{{type}}}","message_timestamp":"2024-01-01T00:00:00Z","subscription_type":"channel.subscribe","subscription_version":"1"}""";
        var json = $"{{\"metadata\":{metadata},\"payload\":{payload}}}";
        return socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
    }
}
