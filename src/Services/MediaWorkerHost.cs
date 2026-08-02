using Microsoft.Extensions.Logging.Console;

namespace NowPlaying.NET.Services;

/// <summary>
/// Runs the in-process GSMTC implementation only in the isolated collector
/// process. Standard output is reserved for length-prefixed binary frames;
/// all diagnostic logging is redirected to standard error.
/// </summary>
internal static class MediaWorkerHost
{
    public static bool IsWorkerProcess(IEnumerable<string> args)
    {
        return args.Any(arg => string.Equals(
            arg,
            MediaWorkerProtocol.WorkerArgument,
            StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var workerArgs = args
            .Where(arg => !string.Equals(
                arg,
                MediaWorkerProtocol.WorkerArgument,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = workerArgs,
            ContentRootPath = AppContext.BaseDirectory
        });

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff ";
        });
        builder.Services.Configure<ConsoleLoggerOptions>(options =>
        {
            options.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        builder.Services.AddSingleton<MediaStateStore>();
        builder.Services.AddSingleton<ArtworkStore>();
        builder.Services.AddSingleton<WindowsMediaSessionWorker>();
        builder.Services.AddSingleton<IMediaController>(
            sp => sp.GetRequiredService<WindowsMediaSessionWorker>());
        builder.Services.AddHostedService(
            sp => sp.GetRequiredService<WindowsMediaSessionWorker>());
        builder.Services.AddHostedService<MediaWorkerProtocolService>();

        try
        {
            using var host = builder.Build();
            await host.RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"Media worker failed: {ex}");
            return 1;
        }
    }
}

internal sealed class MediaWorkerProtocolService : BackgroundService
{
    private readonly MediaStateStore _store;
    private readonly ArtworkStore _artworkStore;
    private readonly IMediaController _controller;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<MediaWorkerProtocolService> _logger;
    private readonly SemaphoreSlim _outputGate = new(1, 1);
    private readonly Stream _input = Console.OpenStandardInput();
    private readonly Stream _output = Console.OpenStandardOutput();

    public MediaWorkerProtocolService(
        MediaStateStore store,
        ArtworkStore artworkStore,
        IMediaController controller,
        IHostApplicationLifetime lifetime,
        ILogger<MediaWorkerProtocolService> logger)
    {
        _store = store;
        _artworkStore = artworkStore;
        _controller = controller;
        _lifetime = lifetime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await WriteMessageAsync(
            new MediaWorkerMessage(MediaWorkerMessageType.Ready),
            stoppingToken);

        var publishTask = PublishUpdatesAsync(stoppingToken);
        var commandTask = ReadCommandsAsync(stoppingToken);

        try
        {
            await Task.WhenAll(publishTask, commandTask);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task PublishUpdatesAsync(CancellationToken stoppingToken)
    {
        var lastArtworkTag = string.Empty;
        lastArtworkTag = await PublishSnapshotAsync(
            _store.Current,
            lastArtworkTag,
            stoppingToken);

        await foreach (var state in _store.Updates.ReadAllAsync(stoppingToken))
        {
            lastArtworkTag = await PublishSnapshotAsync(
                state,
                lastArtworkTag,
                stoppingToken);
        }
    }

    private async Task<string> PublishSnapshotAsync(
        Models.MediaState state,
        string lastArtworkTag,
        CancellationToken stoppingToken)
    {
        var artwork = _artworkStore.Get();
        if (!string.Equals(lastArtworkTag, artwork.ETag, StringComparison.Ordinal))
        {
            await WriteMessageAsync(
                new MediaWorkerMessage(
                    Type: MediaWorkerMessageType.Artwork,
                    ContentType: artwork.Bytes is null ? null : artwork.ContentType,
                    ArtworkBytes: artwork.Bytes),
                stoppingToken);
            lastArtworkTag = artwork.ETag;
        }

        await WriteMessageAsync(
            new MediaWorkerMessage(MediaWorkerMessageType.State, State: state),
            stoppingToken);

        return lastArtworkTag;
    }

    private async Task ReadCommandsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            MediaWorkerMessage? request;
            try
            {
                request = await MediaWorkerProtocol.ReadMessageAsync(_input, stoppingToken);
            }
            catch (InvalidDataException ex)
            {
                _logger.LogWarning(ex, "The media worker command pipe contains an invalid frame.");
                _lifetime.StopApplication();
                return;
            }
            catch (EndOfStreamException ex)
            {
                _logger.LogWarning(ex, "The media worker command pipe ended in a partial frame.");
                _lifetime.StopApplication();
                return;
            }

            if (request is null)
            {
                _lifetime.StopApplication();
                return;
            }

            if (request.RequestId <= 0)
            {
                continue;
            }

            var accepted = request.Type switch
            {
                MediaWorkerMessageType.Control when request.Command is not null =>
                    await _controller.ExecuteAsync(request.Command, stoppingToken),
                MediaWorkerMessageType.Seek when request.PositionMs is not null =>
                    await _controller.SeekAsync(request.PositionMs.Value, stoppingToken),
                _ => false
            };

            await WriteMessageAsync(
                new MediaWorkerMessage(
                    MediaWorkerMessageType.Response,
                    RequestId: request.RequestId,
                    Accepted: accepted),
                stoppingToken);
        }
    }

    private async Task WriteMessageAsync(
        MediaWorkerMessage message,
        CancellationToken cancellationToken)
    {
        await _outputGate.WaitAsync(cancellationToken);
        try
        {
            await MediaWorkerProtocol.WriteMessageAsync(_output, message, cancellationToken);
        }
        finally
        {
            _outputGate.Release();
        }
    }

    public override void Dispose()
    {
        _input.Dispose();
        _output.Dispose();
        _outputGate.Dispose();
        base.Dispose();
    }
}
