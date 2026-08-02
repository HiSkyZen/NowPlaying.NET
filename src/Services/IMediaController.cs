namespace NowPlaying.NET.Services;

public interface IMediaController
{
    Task<bool> ExecuteAsync(string command, CancellationToken cancellationToken);
    Task<bool> SeekAsync(long positionMs, CancellationToken cancellationToken);
}
