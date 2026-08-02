using System.Threading.Channels;
using Windows.Media.Control;
using Windows.Storage.Streams;
using NowPlaying.NET.Models;

namespace NowPlaying.NET.Services;

public sealed class WindowsMediaSessionWorker : BackgroundService, IMediaController
{
    private const int MaxArtworkRetryAttempts = 6;
    private static readonly TimeSpan InitialArtworkRetryDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaximumArtworkRetryDelay = TimeSpan.FromSeconds(8);

    [Flags]
    private enum RefreshKind
    {
        None = 0,
        Session = 1,
        Media = 2,
        Playback = 4,
        Timeline = 8,
        All = Session | Media | Playback | Timeline
    }

    private readonly MediaStateStore _store;
    private readonly ArtworkStore _artworkStore;
    private readonly ILogger<WindowsMediaSessionWorker> _logger;
    private readonly int _refreshIntervalMs;
    private readonly Channel<bool> _refreshSignals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false
        });

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private int _pendingRefreshKinds;
    private bool _mediaLoaded;
    private bool _emptyPublished;
    private string _title = "제목 없음";
    private string _artist = string.Empty;
    private string _album = string.Empty;
    private string _artworkUrl = "/assets/placeholder.svg";
    private int _artworkRetryAttempt;
    private long _nextArtworkRetryUtcTicks;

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
        using var periodicCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task? periodicTask = null;

        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            _manager.SessionsChanged += OnSessionsChanged;

            periodicTask = ProducePeriodicRefreshesAsync(periodicCancellation.Token);
            RequestRefresh(RefreshKind.All);

            while (await _refreshSignals.Reader.WaitToReadAsync(stoppingToken))
            {
                while (_refreshSignals.Reader.TryRead(out _))
                {
                }

                var requested = (RefreshKind)Interlocked.Exchange(ref _pendingRefreshKinds, 0);
                if (requested != RefreshKind.None)
                {
                    await RefreshAsync(requested, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Windows media session service failed.");
            _store.PublishEmpty();
        }
        finally
        {
            periodicCancellation.Cancel();
            if (periodicTask is not null)
            {
                try
                {
                    await periodicTask;
                }
                catch (OperationCanceledException) when (periodicCancellation.IsCancellationRequested)
                {
                }
            }

            DetachSession();
            if (_manager is not null)
            {
                _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
                _manager.SessionsChanged -= OnSessionsChanged;
            }
        }
    }

    public async Task<bool> ExecuteAsync(string command, CancellationToken cancellationToken)
    {
        var session = _session;
        if (session is null)
        {
            return false;
        }

        try
        {
            var result = command.ToLowerInvariant() switch
            {
                "play" => await session.TryPlayAsync(),
                "pause" => await session.TryPauseAsync(),
                "toggle" => await session.TryTogglePlayPauseAsync(),
                "previous" => await session.TrySkipPreviousAsync(),
                "next" => await session.TrySkipNextAsync(),
                _ => false
            };

            RequestRefresh(RefreshKind.Playback | RefreshKind.Timeline);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Media command {Command} failed.", command);
            return false;
        }
    }

    public async Task<bool> SeekAsync(long positionMs, CancellationToken cancellationToken)
    {
        var session = _session;
        if (session is null)
        {
            return false;
        }

        try
        {
            var ticks = checked(Math.Max(0, positionMs) * TimeSpan.TicksPerMillisecond);
            var result = await session.TryChangePlaybackPositionAsync(ticks);
            RequestRefresh(RefreshKind.Timeline);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Seeking to {PositionMs} ms failed.", positionMs);
            return false;
        }
    }

    private async Task ProducePeriodicRefreshesAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_refreshIntervalMs));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            var kinds = RefreshKind.Playback | RefreshKind.Timeline;
            if (IsArtworkRetryDue())
            {
                kinds |= RefreshKind.Media;
            }

            RequestRefresh(kinds);
        }
    }

    private async Task RefreshAsync(RefreshKind requested, CancellationToken cancellationToken)
    {
        if (_manager is null)
        {
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var currentSession = _manager.GetCurrentSession();
            if (!Equals(currentSession, _session))
            {
                AttachSession(currentSession);
                requested |= RefreshKind.All;
            }

            var session = _session;
            if (session is null)
            {
                if (!_emptyPublished)
                {
                    _artworkStore.Set(null, null);
                    _store.PublishEmpty();
                    _emptyPublished = true;
                }

                return;
            }

            _emptyPublished = false;

            if (!_mediaLoaded || requested.HasFlag(RefreshKind.Media))
            {
                await RefreshMediaPropertiesAsync(session);
            }

            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            var controls = playback.Controls;
            var duration = Math.Max(0, (long)(timeline.EndTime - timeline.StartTime).TotalMilliseconds);
            var effectivePosition = timeline.Position - timeline.StartTime;
            var status = playback.PlaybackStatus.ToString().ToLowerInvariant();
            var isPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            if (isPlaying && timeline.LastUpdatedTime != default)
            {
                effectivePosition += DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
            }

            var position = Math.Max(0, (long)effectivePosition.TotalMilliseconds);

            _store.Publish(revision => new MediaState(
                Revision: revision,
                IsAvailable: true,
                SourceAppId: session.SourceAppUserModelId ?? string.Empty,
                Title: _title,
                Artist: _artist,
                Album: _album,
                PlaybackStatus: status,
                IsPlaying: isPlaying,
                PositionMs: Math.Min(position, duration > 0 ? duration : position),
                DurationMs: duration,
                CanPlay: controls.IsPlayEnabled,
                CanPause: controls.IsPauseEnabled,
                CanPrevious: controls.IsPreviousEnabled,
                CanNext: controls.IsNextEnabled,
                CanSeek: controls.IsPlaybackPositionEnabled,
                ArtworkUrl: _artworkUrl));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not refresh the current media session.");
        }
    }

    private async Task RefreshMediaPropertiesAsync(GlobalSystemMediaTransportControlsSession session)
    {
        var media = await session.TryGetMediaPropertiesAsync();

        var nextTitle = string.IsNullOrWhiteSpace(media.Title) ? "제목 없음" : media.Title;
        var nextArtist = media.Artist ?? string.Empty;
        var nextAlbum = media.AlbumTitle ?? string.Empty;
        var mediaIdentityChanged = !string.Equals(_title, nextTitle, StringComparison.Ordinal)
                                   || !string.Equals(_artist, nextArtist, StringComparison.Ordinal)
                                   || !string.Equals(_album, nextAlbum, StringComparison.Ordinal);

        if (mediaIdentityChanged)
        {
            CancelArtworkRetry();
        }

        _title = nextTitle;
        _artist = nextArtist;
        _album = nextAlbum;

        try
        {
            var artwork = await ReadArtworkAsync(media.Thumbnail);
            var artworkTag = _artworkStore.Set(artwork.Bytes, artwork.ContentType);
            if (artwork.Bytes is not null && artworkTag != "empty")
            {
                _artworkUrl = $"/api/artwork?v={artworkTag}";
                CancelArtworkRetry();
            }
            else
            {
                _artworkUrl = "/assets/placeholder.svg";
                ScheduleArtworkRetry();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read artwork for the current media item.");
            _artworkStore.Set(null, null);
            _artworkUrl = "/assets/placeholder.svg";
            ScheduleArtworkRetry();
        }

        _mediaLoaded = true;
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        DetachSession();
        _session = session;
        ResetMediaCache();
        _emptyPublished = false;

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
        if (_session is null)
        {
            return;
        }

        _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
        _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
        _session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        _session = null;
    }

    private void ResetMediaCache()
    {
        _mediaLoaded = false;
        _title = "제목 없음";
        _artist = string.Empty;
        _album = string.Empty;
        _artworkUrl = "/assets/placeholder.svg";
        CancelArtworkRetry();
    }

    private bool IsArtworkRetryDue()
    {
        var retryAtTicks = Volatile.Read(ref _nextArtworkRetryUtcTicks);
        return retryAtTicks > 0 && DateTimeOffset.UtcNow.UtcDateTime.Ticks >= retryAtTicks;
    }

    private void ScheduleArtworkRetry()
    {
        if (_artworkRetryAttempt >= MaxArtworkRetryAttempts)
        {
            Volatile.Write(ref _nextArtworkRetryUtcTicks, 0);
            return;
        }

        var exponent = _artworkRetryAttempt++;
        var delayMilliseconds = Math.Min(
            MaximumArtworkRetryDelay.TotalMilliseconds,
            InitialArtworkRetryDelay.TotalMilliseconds * Math.Pow(2, exponent));
        var retryAt = DateTimeOffset.UtcNow.AddMilliseconds(delayMilliseconds);
        Volatile.Write(ref _nextArtworkRetryUtcTicks, retryAt.UtcDateTime.Ticks);

        _logger.LogDebug(
            "Artwork is not available yet. Retry {Attempt}/{MaximumAttempts} scheduled in {DelayMs} ms.",
            _artworkRetryAttempt,
            MaxArtworkRetryAttempts,
            (int)delayMilliseconds);
    }

    private void CancelArtworkRetry()
    {
        _artworkRetryAttempt = 0;
        Volatile.Write(ref _nextArtworkRetryUtcTicks, 0);
    }

    private void OnCurrentSessionChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        CurrentSessionChangedEventArgs args) => RequestRefresh(RefreshKind.All);

    private void OnSessionsChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        SessionsChangedEventArgs args) => RequestRefresh(RefreshKind.All);

    private void OnMediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args) => RequestRefresh(RefreshKind.Media | RefreshKind.Playback | RefreshKind.Timeline);

    private void OnPlaybackInfoChanged(
        GlobalSystemMediaTransportControlsSession sender,
        PlaybackInfoChangedEventArgs args) => RequestRefresh(RefreshKind.Playback | RefreshKind.Timeline);

    private void OnTimelinePropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        TimelinePropertiesChangedEventArgs args) => RequestRefresh(RefreshKind.Timeline);

    private void RequestRefresh(RefreshKind kinds)
    {
        Interlocked.Or(ref _pendingRefreshKinds, (int)kinds);
        _refreshSignals.Writer.TryWrite(true);
    }

    private static async Task<ArtworkData> ReadArtworkAsync(IRandomAccessStreamReference? reference)
    {
        if (reference is null)
        {
            return ArtworkData.Empty;
        }

        using var stream = await reference.OpenReadAsync();
        if (stream.Size == 0 || stream.Size > 20 * 1024 * 1024)
        {
            return ArtworkData.Empty;
        }

        var requestedLength = checked((int)stream.Size);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)requestedLength);

        var actualLength = checked((int)reader.UnconsumedBufferLength);
        if (actualLength <= 0 || actualLength > 20 * 1024 * 1024)
        {
            return ArtworkData.Empty;
        }

        var bytes = GC.AllocateUninitializedArray<byte>(actualLength);
        reader.ReadBytes(bytes);
        return new ArtworkData(bytes, stream.ContentType);
    }

    private sealed record ArtworkData(byte[]? Bytes, string? ContentType)
    {
        public static ArtworkData Empty { get; } = new(null, null);
    }
}
