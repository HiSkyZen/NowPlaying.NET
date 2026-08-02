using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using NowPlaying.NET.Models;

namespace NowPlaying.NET.Services;

public sealed class WebSocketHub
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<Guid, ClientConnection> _clients = new();
    private readonly SemaphoreSlim _clientSlots;
    private readonly ILogger<WebSocketHub> _logger;

    public WebSocketHub(IConfiguration configuration, ILogger<WebSocketHub> logger)
    {
        _logger = logger;
        var maximumClients = Math.Clamp(
            configuration.GetValue("NowPlaying:MaxWebSocketClients", 8),
            1,
            32);
        _clientSlots = new SemaphoreSlim(maximumClients, maximumClients);
    }

    public async Task AcceptAsync(WebSocket socket, MediaState initialState, CancellationToken cancellationToken)
    {
        if (!await _clientSlots.WaitAsync(0, cancellationToken))
        {
            try
            {
                await socket.CloseAsync(
                    WebSocketCloseStatus.EndpointUnavailable,
                    "Too many clients",
                    CancellationToken.None);
            }
            catch (WebSocketException)
            {
            }
            finally
            {
                socket.Dispose();
            }

            return;
        }

        var id = Guid.NewGuid();
        var connection = new ClientConnection(socket);
        _clients[id] = connection;
        var buffer = ArrayPool<byte>.Shared.Rent(256);

        try
        {
            var initialPayload = JsonSerializer.SerializeToUtf8Bytes(initialState, JsonOptions);
            await SendAsync(connection, initialPayload, cancellationToken);

            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                await socket.CloseAsync(
                    WebSocketCloseStatus.PolicyViolation,
                    "Client messages are not supported",
                    CancellationToken.None);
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
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _clients.TryRemove(id, out _);

            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None);
                }
                catch (WebSocketException)
                {
                }
            }

            socket.Dispose();
            _clientSlots.Release();
        }
    }

    public async Task BroadcastAsync(MediaState state, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);

        foreach (var pair in _clients)
        {
            var connection = pair.Value;
            if (connection.Socket.State != WebSocketState.Open)
            {
                _clients.TryRemove(pair.Key, out _);
                continue;
            }

            try
            {
                await SendAsync(connection, payload, cancellationToken);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                _clients.TryRemove(pair.Key, out _);
            }
        }
    }

    private static async Task SendAsync(
        ClientConnection connection,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        await connection.SendGate.WaitAsync(cancellationToken);
        try
        {
            if (connection.Socket.State == WebSocketState.Open)
            {
                await connection.Socket.SendAsync(
                    payload,
                    WebSocketMessageType.Text,
                    true,
                    cancellationToken);
            }
        }
        finally
        {
            connection.SendGate.Release();
        }
    }

    private sealed class ClientConnection
    {
        public ClientConnection(WebSocket socket)
        {
            Socket = socket;
        }

        public WebSocket Socket { get; }
        public SemaphoreSlim SendGate { get; } = new(1, 1);
    }
}
