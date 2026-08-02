using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace NowPlaying.NET.Services;

/// <summary>
/// Supervises a child process that owns all Windows GSMTC/WinRT objects.
/// Native access violations cannot be caught by managed exception handlers;
/// process isolation keeps those failures outside the tray and web server.
/// </summary>
public sealed class IsolatedWindowsMediaSessionWorker : BackgroundService, IMediaController
{
    private static readonly TimeSpan StableWorkerUptime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(3);

    private readonly MediaStateStore _store;
    private readonly ArtworkStore _artworkStore;
    private readonly ILogger<IsolatedWindowsMediaSessionWorker> _logger;
    private readonly int _refreshIntervalMs;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<bool>> _pendingRequests = new();
    private readonly SemaphoreSlim _inputGate = new(1, 1);
    private readonly object _processGate = new();

    private Process? _process;
    private StreamWriter? _input;
    private long _nextRequestId;

    public IsolatedWindowsMediaSessionWorker(
        MediaStateStore store,
        ArtworkStore artworkStore,
        IConfiguration configuration,
        ILogger<IsolatedWindowsMediaSessionWorker> logger)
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
        var quickFailureCount = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            var startedAt = Stopwatch.GetTimestamp();
            int? exitCode = null;

            try
            {
                exitCode = await RunWorkerOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not run the isolated Windows media worker.");
            }

            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            _artworkStore.Set(null, null);
            _store.PublishEmpty();

            var uptime = Stopwatch.GetElapsedTime(startedAt);
            quickFailureCount = uptime >= StableWorkerUptime
                ? 0
                : Math.Min(quickFailureCount + 1, 6);
            var restartDelay = GetRestartDelay(quickFailureCount);

            if (exitCode is int code)
            {
                _logger.LogWarning(
                    "Windows media worker exited after {Uptime}; exit code 0x{ExitCode:X8}. Restarting in {DelayMs} ms.",
                    uptime,
                    unchecked((uint)code),
                    restartDelay.TotalMilliseconds);
            }
            else
            {
                _logger.LogWarning(
                    "Windows media worker stopped after {Uptime}. Restarting in {DelayMs} ms.",
                    uptime,
                    restartDelay.TotalMilliseconds);
            }

            await Task.Delay(restartDelay, stoppingToken);
        }
    }

    public Task<bool> ExecuteAsync(string command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return Task.FromResult(false);
        }

        return SendRequestAsync(
            new MediaWorkerMessage(
                Type: MediaWorkerProtocol.Control,
                Command: command.Trim()),
            cancellationToken);
    }

    public Task<bool> SeekAsync(long positionMs, CancellationToken cancellationToken)
    {
        return SendRequestAsync(
            new MediaWorkerMessage(
                Type: MediaWorkerProtocol.Seek,
                PositionMs: positionMs),
            cancellationToken);
    }

    private async Task<int> RunWorkerOnceAsync(CancellationToken stoppingToken)
    {
        using var process = new Process
        {
            StartInfo = CreateStartInfo(),
            EnableRaisingEvents = true
        };

        if (!process.Start())
        {
            throw new InvalidOperationException("The isolated Windows media worker did not start.");
        }

        SetCurrentProcess(process);
        _logger.LogInformation("Started isolated Windows media worker with PID {ProcessId}.", process.Id);

        var stderrTask = PumpStandardErrorAsync(process, stoppingToken);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(stoppingToken);
                if (line is null)
                {
                    break;
                }

                HandleWorkerMessage(line, process.Id);
            }

            if (!process.HasExited)
            {
                await process.WaitForExitAsync(stoppingToken);
            }

            return process.ExitCode;
        }
        finally
        {
            ClearCurrentProcess(process);
            FailPendingRequests();
            await StopWorkerProcessAsync(process);

            try
            {
                await stderrTask;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
        }
    }

    private async Task<bool> SendRequestAsync(
        MediaWorkerMessage request,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var requestId = Interlocked.Increment(ref _nextRequestId);
        request = request with { RequestId = requestId };
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[requestId] = completion;

        try
        {
            var json = JsonSerializer.Serialize(request, MediaWorkerProtocol.JsonOptions);
            await _inputGate.WaitAsync(cancellationToken);
            try
            {
                StreamWriter? input;
                lock (_processGate)
                {
                    input = _input;
                }

                if (input is null)
                {
                    return false;
                }

                await input.WriteLineAsync(json.AsMemory(), cancellationToken);
                await input.FlushAsync(cancellationToken);
            }
            catch (IOException ex)
            {
                _logger.LogDebug(ex, "The Windows media worker command pipe closed.");
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                _inputGate.Release();
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CommandTimeout);

            try
            {
                return await completion.Task.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _pendingRequests.TryRemove(requestId, out _);
        }
    }

    private void HandleWorkerMessage(string line, int processId)
    {
        MediaWorkerMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<MediaWorkerMessage>(
                line,
                MediaWorkerProtocol.JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Ignored invalid output from media worker PID {ProcessId}.", processId);
            return;
        }

        if (message is null)
        {
            return;
        }

        switch (message.Type)
        {
            case MediaWorkerProtocol.Ready:
                _logger.LogDebug("Windows media worker PID {ProcessId} is ready.", processId);
                break;

            case MediaWorkerProtocol.Artwork:
                ApplyArtwork(message);
                break;

            case MediaWorkerProtocol.State when message.State is not null:
                var state = message.State;
                _store.Publish(revision => state with { Revision = revision });
                break;

            case MediaWorkerProtocol.Response:
                if (_pendingRequests.TryRemove(message.RequestId, out var completion))
                {
                    completion.TrySetResult(message.Accepted);
                }
                break;
        }
    }

    private void ApplyArtwork(MediaWorkerMessage message)
    {
        if (string.IsNullOrEmpty(message.ArtworkBase64))
        {
            _artworkStore.Set(null, null);
            return;
        }

        try
        {
            var bytes = Convert.FromBase64String(message.ArtworkBase64);
            _artworkStore.Set(bytes, message.ContentType);
        }
        catch (FormatException ex)
        {
            _logger.LogWarning(ex, "Ignored malformed artwork from the Windows media worker.");
            _artworkStore.Set(null, null);
        }
    }

    private void SetCurrentProcess(Process process)
    {
        lock (_processGate)
        {
            _process = process;
            _input = process.StandardInput;
        }
    }

    private void ClearCurrentProcess(Process process)
    {
        lock (_processGate)
        {
            if (!ReferenceEquals(_process, process))
            {
                return;
            }

            _process = null;
            _input = null;
        }
    }

    private void FailPendingRequests()
    {
        foreach (var pending in _pendingRequests.ToArray())
        {
            if (_pendingRequests.TryRemove(pending.Key, out var completion))
            {
                completion.TrySetResult(false);
            }
        }
    }

    private async Task PumpStandardErrorAsync(Process process, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var line = await process.StandardError.ReadLineAsync(stoppingToken);
            if (line is null)
            {
                return;
            }

            _logger.LogDebug("Media worker PID {ProcessId}: {Message}", process.Id, line);
        }
    }

    private static async Task StopWorkerProcessAsync(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (InvalidOperationException)
        {
        }

        if (process.HasExited)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(GracefulStopTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    private ProcessStartInfo CreateStartInfo()
    {
        var processPath = Environment.ProcessPath
                          ?? throw new InvalidOperationException("Could not resolve the current executable path.");
        var startInfo = new ProcessStartInfo
        {
            FileName = processPath,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        if (string.Equals(
                Path.GetFileNameWithoutExtension(processPath),
                "dotnet",
                StringComparison.OrdinalIgnoreCase))
        {
            var entryAssembly = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrWhiteSpace(entryAssembly))
            {
                throw new InvalidOperationException("Could not resolve the entry assembly path.");
            }

            startInfo.ArgumentList.Add(entryAssembly);
        }

        startInfo.ArgumentList.Add(MediaWorkerProtocol.WorkerArgument);
        startInfo.ArgumentList.Add($"--NowPlaying:RefreshIntervalMs={_refreshIntervalMs}");
        return startInfo;
    }

    private static TimeSpan GetRestartDelay(int quickFailureCount)
    {
        var exponent = Math.Clamp(quickFailureCount, 0, 5);
        return TimeSpan.FromMilliseconds(Math.Min(10_000, 250 * (1 << exponent)));
    }

    public override void Dispose()
    {
        _inputGate.Dispose();
        base.Dispose();
    }
}
