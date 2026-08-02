using System.Text.Json;
using Microsoft.Extensions.Logging.Console;

namespace NowPlaying.NET.Services;

/// <summary>
/// Runs the in-process GSMTC implementation only in the isolated collector
/// process. Standard output is reserved for newline-delimited protocol data;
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
            new MediaWorkerMessage(MediaWorkerProtocol.Ready),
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
                    Type: MediaWorkerProtocol.Artwork,
                    ContentType: artwork.Bytes is null ? null : artwork.ContentType,
                    ArtworkBase64: artwork.Bytes is null
                        ? null
                        : Convert.ToBase64String(artwork.Bytes)),
                stoppingToken);
            lastArtworkTag = artwork.ETag;
        }

        await WriteMessageAsync(
            new MediaWorkerMessage(MediaWorkerProtocol.State, State: state),
            stoppingToken);

        return lastArtworkTag;
    }

    private async Task ReadCommandsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var line = await Console.In.ReadLineAsync(stoppingToken);
            if (line is null)
            {
                _lifetime.StopApplication();
                return;
            }

            MediaWorkerMessage? request;
            try
            {
                request = JsonSerializer.Deserialize<MediaWorkerMessage>(
                    line,
                    MediaWorkerProtocol.JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Ignored an invalid media worker request.");
                continue;
            }

            if (request is null || request.RequestId <= 0)
            {
                continue;
            }

            var accepted = request.Type switch
            {
                MediaWorkerProtocol.Control when request.Command is not null =>
                    await _controller.ExecuteAsync(request.Command, stoppingToken),
                MediaWorkerProtocol.Seek when request.PositionMs is not null =>
                    await _controller.SeekAsync(request.PositionMs.Value, stoppingToken),
                _ => false
            };

            await WriteMessageAsync(
                new MediaWorkerMessage(
                    MediaWorkerProtocol.Response,
                    RequestId: request.RequestId,
                    Accepted: accepted),
                stoppingToken);
        }
    }

    private async Task WriteMessageAsync(
        MediaWorkerMessage message,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(message, MediaWorkerProtocol.JsonOptions);
        await _outputGate.WaitAsync(cancellationToken);
        try
        {
            await Console.Out.WriteLineAsync(json.AsMemory(), cancellationToken);
            await Console.Out.FlushAsync(cancellationToken);
        }
        finally
        {
            _outputGate.Release();
        }
    }

    public override void Dispose()
    {
        _outputGate.Dispose();
        base.Dispose();
    }
}
