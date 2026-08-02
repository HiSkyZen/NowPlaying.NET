using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using NowPlaying.NET.Models;

namespace NowPlaying.NET.Services;

public sealed class WebSocketHub
{
    private const int MaxClients = 8;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<Guid, ClientConnection> _clients = new();
    private readonly ILogger<WebSocketHub> _logger;
    private int _activeClientCount;

    public WebSocketHub(ILogger<WebSocketHub> logger)
    {
        _logger = logger;
    }

    public async Task AcceptAsync(
        WebSocket socket,
        MediaState initialState,
        CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var client = new ClientConnection(socket);
        var activeCount = Interlocked.Increment(ref _activeClientCount);
        if (activeCount > MaxClients)
        {
            Interlocked.Decrement(ref _activeClientCount);
            await SafeCloseAsync(
                client,
                WebSocketCloseStatus.PolicyViolation,
                "Too many clients.");
            client.Dispose();
            return;
        }

        _clients[id] = client;
        var receiveBuffer = ArrayPool<byte>.Shared.Rent(256);

        try
        {
            await SendPayloadAsync(
                client,
                JsonSerializer.SerializeToUtf8Bytes(initialState, JsonOptions),
                cancellationToken);

            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(
                    new ArraySegment<byte>(receiveBuffer),
                    cancellationToken);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                // This socket is server-to-client only. Reject unexpected
                // client payloads instead of accumulating or parsing them.
                await SafeCloseAsync(
                    client,
                    WebSocketCloseStatus.PolicyViolation,
                    "Client messages are not supported.");
                break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebSocketException ex)
        {
            _logger.LogDebug(ex, "WebSocket client disconnected.");
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            // A single browser connection must never terminate the broadcast
            // worker or the process.
            _logger.LogWarning(ex, "Unexpected WebSocket client failure was isolated.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(receiveBuffer);
            _clients.TryRemove(id, out _);
            Interlocked.Decrement(ref _activeClientCount);
            await SafeCloseAsync(client, WebSocketCloseStatus.NormalClosure, "Closed");
            client.Dispose();
        }
    }

    public async Task BroadcastAsync(MediaState state, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);

        foreach (var pair in _clients)
        {
            var client = pair.Value;
            if (client.Socket.State != WebSocketState.Open)
            {
                if (_clients.TryRemove(pair.Key, out var removed))
                {
                    removed.Dispose();
                }
                continue;
            }

            try
            {
                await SendPayloadAsync(client, payload, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "WebSocket broadcast client was removed.");
                if (_clients.TryRemove(pair.Key, out var removed))
                {
                    removed.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unexpected WebSocket broadcast failure was isolated.");
                if (_clients.TryRemove(pair.Key, out var removed))
                {
                    removed.Dispose();
                }
            }
        }
    }

    private static async Task SendPayloadAsync(
        ClientConnection client,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        await client.SendGate.WaitAsync(cancellationToken);
        try
        {
            if (client.Socket.State != WebSocketState.Open)
            {
                return;
            }

            await client.Socket.SendAsync(
                new ArraySegment<byte>(payload),
                WebSocketMessageType.Text,
                endOfMessage: true,
                cancellationToken);
        }
        finally
        {
            client.SendGate.Release();
        }
    }

    private static async Task SafeCloseAsync(
        ClientConnection client,
        WebSocketCloseStatus status,
        string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await client.SendGate.WaitAsync(timeout.Token);
            try
            {
                if (client.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await client.Socket.CloseAsync(status, description, timeout.Token);
                }
            }
            finally
            {
                client.SendGate.Release();
            }
        }
        catch (Exception ex) when (ex is WebSocketException
                                      or ObjectDisposedException
                                      or InvalidOperationException
                                      or OperationCanceledException)
        {
        }
    }

    private sealed class ClientConnection : IDisposable
    {
        private int _disposed;

        public ClientConnection(WebSocket socket)
        {
            Socket = socket;
        }

        public WebSocket Socket { get; }
        public SemaphoreSlim SendGate { get; } = new(1, 1);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Socket.Dispose();
            // Do not dispose SendGate here. A stale concurrent-dictionary
            // enumerator may still be unwinding a send and must be able to
            // release the gate safely. It becomes collectible with this client.
        }
    }
}
