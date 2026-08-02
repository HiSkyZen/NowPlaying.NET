using System.Threading.Channels;
using NowPlaying.NET.Models;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace NowPlaying.NET.Services;

/// <summary>
/// Owns every GSMTC/WinRT object used by the application.
///
/// WinRT session access, session replacement, event subscription changes,
/// transport commands and seeks are all serialized through one work queue.
/// This prevents a request thread from using a session while the background
/// refresh path is detaching or replacing that same native object.
/// </summary>
public sealed class WindowsMediaSessionWorker : BackgroundService, IMediaController
{
    [Flags]
    private enum RefreshKind
    {
        None = 0,
        Session = 1 << 0,
        Media = 1 << 1,
        Playback = 1 << 2,
        Timeline = 1 << 3,
        All = Session | Media | Playback | Timeline
    }

    private abstract record WorkItem;

    private sealed record RefreshWorkItem : WorkItem
    {
        public static RefreshWorkItem Instance { get; } = new();
    }

    private sealed record CommandWorkItem(
        string Command,
        CancellationToken CancellationToken,
        TaskCompletionSource<bool> Completion) : WorkItem;

    private sealed record SeekWorkItem(
        long PositionMs,
        CancellationToken CancellationToken,
        TaskCompletionSource<bool> Completion) : WorkItem;

    private sealed record ArtworkData(byte[]? Bytes, string? ContentType)
    {
        public static ArtworkData Empty { get; } = new(null, null);
    }

    private const int MaxArtworkBytes = 20 * 1024 * 1024;
    private const int MaxArtworkRetryCount = 6;
    private static readonly TimeSpan[] ArtworkRetryDelays =
    {
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(8)
    };

    private readonly MediaStateStore _store;
    private readonly ArtworkStore _artworkStore;
    private readonly ILogger<WindowsMediaSessionWorker> _logger;
    private readonly int _refreshIntervalMs;

    private readonly Channel<WorkItem> _workItems = Channel.CreateBounded<WorkItem>(
        new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    private int _pendingRefreshKinds;
    private int _refreshMarkerQueued;
    private int _stopping;
    private bool _publishedEmpty;

    private string _title = "제목 없음";
    private string _artist = string.Empty;
    private string _album = string.Empty;
    private string _artworkUrl = "/assets/placeholder.svg";
    private bool _mediaLoaded;

    private bool _playbackLoaded;
    private string _playbackStatus = "closed";
    private bool _isPlaying;
    private bool _canPlay;
    private bool _canPause;
    private bool _canPrevious;
    private bool _canNext;
    private bool _canSeek;

    private bool _timelineLoaded;
    private long _positionAtSampleMs;
    private long _durationMs;
    private DateTimeOffset _positionSampledUtc;

    private int _artworkRetryCount;
    private DateTimeOffset _nextArtworkRetryUtc;

    public WindowsMediaSessionWorker(
        MediaStateStore store,
        ArtworkStore artworkStore,
        IConfiguration configuration,
        ILogger<WindowsMediaSessionWorker> logger)
    {
        _store = store;
        _artworkStore = artworkStore;
        _logger = logger;
        _refreshIntervalMs = Math.Clamp(
            configuration.GetValue("NowPlaying:RefreshIntervalMs", 1000),
            250,
            10_000);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var workerLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var workerToken = workerLifetime.Token;
        Task? periodicRefreshTask = null;

        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            _manager.SessionsChanged += OnSessionsChanged;

            periodicRefreshTask = RunPeriodicRefreshAsync(workerToken);
            QueueRefresh(RefreshKind.All);

            await foreach (var item in _workItems.Reader.ReadAllAsync(workerToken))
            {
                await ProcessWorkItemAsync(item, workerToken);
                RequeuePendingRefreshIfNecessary();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Keep the failure visible in logs without allowing a managed
            // BackgroundService exception to tear down the whole tray process.
            _logger.LogError(ex, "Windows media session service failed.");
            PublishEmptyOnce();
        }
        finally
        {
            Interlocked.Exchange(ref _stopping, 1);
            workerLifetime.Cancel();
            _workItems.Writer.TryComplete();

            if (periodicRefreshTask is not null)
            {
                try
                {
                    await periodicRefreshTask;
                }
                catch (OperationCanceledException) when (workerToken.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Periodic GSMTC refresh task stopped unexpectedly.");
                }
            }

            // Event removal and session replacement happen only on this worker
            // path. No request thread is permitted to touch _session directly.
            DetachSession();

            if (_manager is not null)
            {
                try
                {
                    _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
                    _manager.SessionsChanged -= OnSessionsChanged;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not detach GSMTC manager event handlers during shutdown.");
                }

                _manager = null;
            }

            FailPendingRequests();
        }
    }

    public Task<bool> ExecuteAsync(string command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command) || cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new CommandWorkItem(command, cancellationToken, completion);
        return EnqueueRequestAsync(item, completion, cancellationToken);
    }

    public Task<bool> SeekAsync(long positionMs, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new SeekWorkItem(positionMs, cancellationToken, completion);
        return EnqueueRequestAsync(item, completion, cancellationToken);
    }

    private async Task<bool> EnqueueRequestAsync(
        WorkItem item,
        TaskCompletionSource<bool> completion,
        CancellationToken cancellationToken)
    {
        if (!_workItems.Writer.TryWrite(item))
        {
            return false;
        }

        using var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(),
            completion);

        try
        {
            return await completion.Task;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task RunPeriodicRefreshAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_refreshIntervalMs));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            // Session is included as a low-cost safety net in case a native
            // CurrentSessionChanged callback is delayed or lost.
            QueueRefresh(RefreshKind.Session | RefreshKind.Playback | RefreshKind.Timeline);
        }
    }

    private async Task ProcessWorkItemAsync(WorkItem item, CancellationToken stoppingToken)
    {
        switch (item)
        {
            case RefreshWorkItem:
                Interlocked.Exchange(ref _refreshMarkerQueued, 0);
                var refreshKinds = (RefreshKind)Interlocked.Exchange(ref _pendingRefreshKinds, 0);
                if (refreshKinds != RefreshKind.None)
                {
                    await RefreshAsync(refreshKinds, stoppingToken);
                }
                break;

            case CommandWorkItem command:
                await ProcessCommandAsync(command);
                break;

            case SeekWorkItem seek:
                await ProcessSeekAsync(seek);
                break;
        }
    }

    private async Task ProcessCommandAsync(CommandWorkItem request)
    {
        if (request.CancellationToken.IsCancellationRequested)
        {
            request.Completion.TrySetResult(false);
            return;
        }

        var session = _session;
        if (session is null)
        {
            request.Completion.TrySetResult(false);
            return;
        }

        try
        {
            var accepted = request.Command.Trim().ToLowerInvariant() switch
            {
                "play" => await session.TryPlayAsync(),
                "pause" => await session.TryPauseAsync(),
                "toggle" => await session.TryTogglePlayPauseAsync(),
                "previous" => await session.TrySkipPreviousAsync(),
                "next" => await session.TrySkipNextAsync(),
                _ => false
            };

            request.Completion.TrySetResult(accepted);
            if (accepted)
            {
                QueueRefresh(RefreshKind.Playback | RefreshKind.Timeline);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Media command {Command} failed.", request.Command);
            request.Completion.TrySetResult(false);
            QueueRefresh(RefreshKind.Session | RefreshKind.Playback | RefreshKind.Timeline);
        }
    }

    private async Task ProcessSeekAsync(SeekWorkItem request)
    {
        if (request.CancellationToken.IsCancellationRequested)
        {
            request.Completion.TrySetResult(false);
            return;
        }

        var session = _session;
        if (session is null)
        {
            request.Completion.TrySetResult(false);
            return;
        }

        try
        {
            var ticks = checked(Math.Max(0, request.PositionMs) * TimeSpan.TicksPerMillisecond);
            var accepted = await session.TryChangePlaybackPositionAsync(ticks);
            request.Completion.TrySetResult(accepted);

            if (accepted)
            {
                QueueRefresh(RefreshKind.Playback | RefreshKind.Timeline);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Seeking to {PositionMs} ms failed.", request.PositionMs);
            request.Completion.TrySetResult(false);
            QueueRefresh(RefreshKind.Session | RefreshKind.Playback | RefreshKind.Timeline);
        }
    }

    private async Task RefreshAsync(RefreshKind requestedKinds, CancellationToken stoppingToken)
    {
        if (_manager is null || stoppingToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            var kinds = requestedKinds;

            if ((kinds & RefreshKind.Session) != 0)
            {
                var currentSession = _manager.GetCurrentSession();
                if (!Equals(currentSession, _session))
                {
                    AttachSession(currentSession);
                    kinds |= RefreshKind.Media | RefreshKind.Playback | RefreshKind.Timeline;
                }
            }

            var session = _session;
            if (session is null)
            {
                CancelArtworkRetry();
                _mediaLoaded = false;
                _artworkUrl = "/assets/placeholder.svg";
                _artworkStore.Set(null, null);
                PublishEmptyOnce();
                return;
            }

            _publishedEmpty = false;

            if (ArtworkRetryIsDue())
            {
                kinds |= RefreshKind.Media;
            }

            if (!_mediaLoaded || (kinds & RefreshKind.Media) != 0)
            {
                await RefreshMediaPropertiesAsync(session);
            }

            if (!_playbackLoaded || (kinds & RefreshKind.Playback) != 0)
            {
                RefreshPlaybackInfo(session);
            }

            if (!_timelineLoaded || (kinds & RefreshKind.Timeline) != 0)
            {
                RefreshTimelineProperties(session);
            }

            var position = GetEstimatedPositionMs(DateTimeOffset.UtcNow);

            _store.Publish(revision => new MediaState(
                Revision: revision,
                IsAvailable: true,
                SourceAppId: session.SourceAppUserModelId ?? string.Empty,
                Title: _title,
                Artist: _artist,
                Album: _album,
                PlaybackStatus: _playbackStatus,
                IsPlaying: _isPlaying,
                PositionMs: position,
                DurationMs: _durationMs,
                CanPlay: _canPlay,
                CanPause: _canPause,
                CanPrevious: _canPrevious,
                CanNext: _canNext,
                CanSeek: _canSeek,
                ArtworkUrl: _artworkUrl));
        }
        catch (Exception ex)
        {
            // WinRT wrappers may become invalid while their source app exits.
            // Do not reuse the suspect session after an interop failure.
            _logger.LogDebug(ex, "Could not refresh the current media session; session will be reacquired on the next periodic refresh.");
            DetachSession();
        }
    }

    private async Task RefreshMediaPropertiesAsync(
        GlobalSystemMediaTransportControlsSession session)
    {
        var media = await session.TryGetMediaPropertiesAsync();

        var nextTitle = string.IsNullOrWhiteSpace(media.Title) ? "제목 없음" : media.Title;
        var nextArtist = media.Artist ?? string.Empty;
        var nextAlbum = media.AlbumTitle ?? string.Empty;
        var identityChanged = !string.Equals(_title, nextTitle, StringComparison.Ordinal)
                              || !string.Equals(_artist, nextArtist, StringComparison.Ordinal)
                              || !string.Equals(_album, nextAlbum, StringComparison.Ordinal);

        if (identityChanged)
        {
            CancelArtworkRetry();
            _artworkUrl = "/assets/placeholder.svg";
            _artworkStore.Set(null, null);
        }

        _title = nextTitle;
        _artist = nextArtist;
        _album = nextAlbum;
        _mediaLoaded = true;

        try
        {
            var artwork = await ReadArtworkAsync(media.Thumbnail);
            if (artwork.Bytes is not null)
            {
                var artworkTag = _artworkStore.Set(artwork.Bytes, artwork.ContentType);
                _artworkUrl = $"/api/artwork?v={artworkTag}";
                CancelArtworkRetry();
            }
            else
            {
                if (identityChanged)
                {
                    _artworkUrl = "/assets/placeholder.svg";
                }

                ScheduleArtworkRetry();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Album artwork is not ready yet; a bounded retry was scheduled.");
            ScheduleArtworkRetry();
        }
    }

    private void RefreshPlaybackInfo(GlobalSystemMediaTransportControlsSession session)
    {
        var sampledAt = DateTimeOffset.UtcNow;
        AdvanceCachedPosition(sampledAt);

        var playback = session.GetPlaybackInfo();
        var controls = playback.Controls;
        _playbackStatus = playback.PlaybackStatus.ToString().ToLowerInvariant();
        _isPlaying = playback.PlaybackStatus ==
                     GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        _canPlay = controls.IsPlayEnabled;
        _canPause = controls.IsPauseEnabled;
        _canPrevious = controls.IsPreviousEnabled;
        _canNext = controls.IsNextEnabled;
        _canSeek = controls.IsPlaybackPositionEnabled;
        _playbackLoaded = true;
        _positionSampledUtc = sampledAt;
    }

    private void RefreshTimelineProperties(GlobalSystemMediaTransportControlsSession session)
    {
        var timeline = session.GetTimelineProperties();
        var sampledAt = DateTimeOffset.UtcNow;
        var duration = Math.Max(
            0,
            (long)(timeline.EndTime - timeline.StartTime).TotalMilliseconds);
        var effectivePosition = timeline.Position - timeline.StartTime;

        if (_isPlaying && timeline.LastUpdatedTime != default)
        {
            effectivePosition += sampledAt - timeline.LastUpdatedTime;
        }

        var position = Math.Max(0, (long)effectivePosition.TotalMilliseconds);
        _durationMs = duration;
        _positionAtSampleMs = ClampPosition(position, duration);
        _positionSampledUtc = sampledAt;
        _timelineLoaded = true;
    }

    private void AdvanceCachedPosition(DateTimeOffset sampledAt)
    {
        if (!_timelineLoaded || !_isPlaying || _positionSampledUtc == default)
        {
            return;
        }

        var elapsedMs = Math.Max(0, (long)(sampledAt - _positionSampledUtc).TotalMilliseconds);
        _positionAtSampleMs = ClampPosition(_positionAtSampleMs + elapsedMs, _durationMs);
    }

    private long GetEstimatedPositionMs(DateTimeOffset sampledAt)
    {
        if (!_timelineLoaded)
        {
            return 0;
        }

        var position = _positionAtSampleMs;
        if (_isPlaying && _positionSampledUtc != default)
        {
            position += Math.Max(0, (long)(sampledAt - _positionSampledUtc).TotalMilliseconds);
        }

        return ClampPosition(position, _durationMs);
    }

    private static long ClampPosition(long positionMs, long durationMs)
    {
        var position = Math.Max(0, positionMs);
        return durationMs > 0 ? Math.Min(position, durationMs) : position;
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        DetachSession();
        _session = session;
        ResetCachedMedia();

        if (_session is null)
        {
            return;
        }

        _session.MediaPropertiesChanged += OnMediaPropertiesChanged;
        _session.PlaybackInfoChanged += OnPlaybackInfoChanged;
        _session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
    }

    private void DetachSession()
    {
        var session = _session;
        _session = null;

        if (session is null)
        {
            return;
        }

        try
        {
            session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not detach one or more GSMTC session event handlers.");
        }
    }

    private void ResetCachedMedia()
    {
        _title = "제목 없음";
        _artist = string.Empty;
        _album = string.Empty;
        _mediaLoaded = false;
        _artworkUrl = "/assets/placeholder.svg";
        _playbackLoaded = false;
        _playbackStatus = "closed";
        _isPlaying = false;
        _canPlay = false;
        _canPause = false;
        _canPrevious = false;
        _canNext = false;
        _canSeek = false;
        _timelineLoaded = false;
        _positionAtSampleMs = 0;
        _durationMs = 0;
        _positionSampledUtc = default;
        CancelArtworkRetry();
    }

    private void PublishEmptyOnce()
    {
        if (_publishedEmpty)
        {
            return;
        }

        _publishedEmpty = true;
        _store.PublishEmpty();
    }

    private void OnCurrentSessionChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        CurrentSessionChangedEventArgs args)
    {
        QueueRefresh(RefreshKind.All);
    }

    private void OnSessionsChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        SessionsChangedEventArgs args)
    {
        QueueRefresh(RefreshKind.All);
    }

    private void OnMediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args)
    {
        QueueRefresh(RefreshKind.Media | RefreshKind.Playback | RefreshKind.Timeline);
    }

    private void OnPlaybackInfoChanged(
        GlobalSystemMediaTransportControlsSession sender,
        PlaybackInfoChangedEventArgs args)
    {
        QueueRefresh(RefreshKind.Playback | RefreshKind.Timeline);
    }

    private void OnTimelinePropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        TimelinePropertiesChangedEventArgs args)
    {
        QueueRefresh(RefreshKind.Timeline);
    }

    private void QueueRefresh(RefreshKind kinds)
    {
        if (kinds == RefreshKind.None || Volatile.Read(ref _stopping) != 0)
        {
            return;
        }

        Interlocked.Or(ref _pendingRefreshKinds, (int)kinds);

        if (Interlocked.CompareExchange(ref _refreshMarkerQueued, 1, 0) != 0)
        {
            return;
        }

        if (!_workItems.Writer.TryWrite(RefreshWorkItem.Instance))
        {
            Interlocked.Exchange(ref _refreshMarkerQueued, 0);
        }
    }

    private void RequeuePendingRefreshIfNecessary()
    {
        if (Volatile.Read(ref _pendingRefreshKinds) == 0
            || Volatile.Read(ref _refreshMarkerQueued) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _refreshMarkerQueued, 1, 0) == 0
            && !_workItems.Writer.TryWrite(RefreshWorkItem.Instance))
        {
            Interlocked.Exchange(ref _refreshMarkerQueued, 0);
        }
    }

    private bool ArtworkRetryIsDue()
    {
        return _artworkRetryCount > 0
               && _artworkRetryCount <= MaxArtworkRetryCount
               && DateTimeOffset.UtcNow >= _nextArtworkRetryUtc;
    }

    private void ScheduleArtworkRetry()
    {
        if (_artworkRetryCount >= MaxArtworkRetryCount)
        {
            CancelArtworkRetry();
            return;
        }

        var delay = ArtworkRetryDelays[_artworkRetryCount];
        _artworkRetryCount++;
        _nextArtworkRetryUtc = DateTimeOffset.UtcNow + delay;
    }

    private void CancelArtworkRetry()
    {
        _artworkRetryCount = 0;
        _nextArtworkRetryUtc = default;
    }

    private void FailPendingRequests()
    {
        while (_workItems.Reader.TryRead(out var item))
        {
            switch (item)
            {
                case CommandWorkItem command:
                    command.Completion.TrySetResult(false);
                    break;
                case SeekWorkItem seek:
                    seek.Completion.TrySetResult(false);
                    break;
            }
        }
    }

    private static async Task<ArtworkData> ReadArtworkAsync(
        IRandomAccessStreamReference? reference)
    {
        if (reference is null)
        {
            return ArtworkData.Empty;
        }

        using var stream = await reference.OpenReadAsync();
        if (stream.Size == 0 || stream.Size > MaxArtworkBytes)
        {
            return ArtworkData.Empty;
        }

        var requestedLength = checked((uint)stream.Size);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        var loadedLength = await reader.LoadAsync(requestedLength);
        var actualLength = Math.Min(loadedLength, reader.UnconsumedBufferLength);

        if (actualLength == 0 || actualLength > MaxArtworkBytes)
        {
            return ArtworkData.Empty;
        }

        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)actualLength));
        reader.ReadBytes(bytes);
        return new ArtworkData(bytes, stream.ContentType);
    }
}
