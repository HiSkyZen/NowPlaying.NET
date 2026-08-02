namespace NowPlaying.NET.Services;

public sealed class StateBroadcastWorker : BackgroundService
{
    private readonly MediaStateStore _store;
    private readonly WebSocketHub _hub;

    public StateBroadcastWorker(MediaStateStore store, WebSocketHub hub)
    {
        _store = store;
        _hub = hub;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var state in _store.Updates.ReadAllAsync(stoppingToken))
        {
            await _hub.BroadcastAsync(state, stoppingToken);
        }
    }
}
