using NowPlaying.NET.Models;

namespace NowPlaying.NET.Services;

public sealed class DemoMediaWorker : BackgroundService, IMediaController
{
    private readonly MediaStateStore _store;
    private readonly object _gate = new();
    private bool _isPlaying = true;
    private long _positionMs = 96_000;
    private readonly long _durationMs = 196_000;
    private DateTimeOffset _baseTime = DateTimeOffset.UtcNow;

    public DemoMediaWorker(MediaStateStore store)
    {
        _store = store;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Publish();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            lock (_gate)
            {
                if (_isPlaying)
                {
                    var now = DateTimeOffset.UtcNow;
                    _positionMs += (long)(now - _baseTime).TotalMilliseconds;
                    _baseTime = now;
                    if (_positionMs >= _durationMs)
                    {
                        _positionMs = 0;
                    }
                }
                else
                {
                    _baseTime = DateTimeOffset.UtcNow;
                }
            }

            Publish();
        }
    }

    public Task<bool> ExecuteAsync(string command, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            SnapshotPosition();
            switch (command.ToLowerInvariant())
            {
                case "play":
                    _isPlaying = true;
                    break;
                case "pause":
                    _isPlaying = false;
                    break;
                case "toggle":
                    _isPlaying = !_isPlaying;
                    break;
                case "previous":
                    _positionMs = 0;
                    break;
                case "next":
                    _positionMs = 0;
                    break;
                default:
                    return Task.FromResult(false);
            }

            _baseTime = DateTimeOffset.UtcNow;
        }

        Publish();
        return Task.FromResult(true);
    }

    public Task<bool> SeekAsync(long positionMs, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _positionMs = Math.Clamp(positionMs, 0, _durationMs);
            _baseTime = DateTimeOffset.UtcNow;
        }

        Publish();
        return Task.FromResult(true);
    }

    private void SnapshotPosition()
    {
        if (_isPlaying)
        {
            var now = DateTimeOffset.UtcNow;
            _positionMs += (long)(now - _baseTime).TotalMilliseconds;
            _baseTime = now;
        }
    }

    private void Publish()
    {
        long position;
        bool playing;
        lock (_gate)
        {
            position = _positionMs;
            playing = _isPlaying;
        }

        _store.Publish(revision => new MediaState(
            Revision: revision,
            IsAvailable: true,
            SourceAppId: "OpenTwomon.Demo",
            Title: "Retina Now Playing",
            Artist: "OpenTwomon",
            Album: "C# Prototype",
            PlaybackStatus: playing ? "playing" : "paused",
            IsPlaying: playing,
            PositionMs: position,
            DurationMs: _durationMs,
            CanPlay: true,
            CanPause: true,
            CanPrevious: true,
            CanNext: true,
            CanSeek: true,
            ArtworkUrl: "/assets/placeholder.svg"));
    }
}
