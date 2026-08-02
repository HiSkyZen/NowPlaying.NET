namespace NowPlaying.NET.Services;

public sealed class StateBroadcastWorker : BackgroundService
{
    private readonly MediaStateStore _store;
    private readonly WebSocketHub _hub;
    private readonly ILogger<StateBroadcastWorker> _logger;

    public StateBroadcastWorker(
        MediaStateStore store,
        WebSocketHub hub,
        ILogger<StateBroadcastWorker> logger)
    {
        _store = store;
        _hub = hub;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var state in _store.Updates.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await _hub.BroadcastAsync(state, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Keep one faulty client or serialization edge case from
                    // terminating the hosted service and therefore the app.
                    _logger.LogWarning(ex, "A state broadcast failure was isolated.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "State broadcast service stopped unexpectedly.");
        }
    }
}
