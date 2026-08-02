using System.Threading.Channels;
using NowPlaying.NET.Models;

namespace NowPlaying.NET.Services;

public sealed class MediaStateStore
{
    private readonly object _gate = new();
    private readonly Channel<MediaState> _updates = Channel.CreateBounded<MediaState>(
        new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private MediaState _current = MediaState.Empty();
    private long _revision;

    public MediaState Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public ChannelReader<MediaState> Updates => _updates.Reader;

    public MediaState Publish(Func<long, MediaState> factory)
    {
        MediaState state;
        lock (_gate)
        {
            var revision = ++_revision;
            state = factory(revision);
            _current = state;
        }

        _updates.Writer.TryWrite(state);
        return state;
    }

    public MediaState PublishEmpty()
    {
        return Publish(MediaState.Empty);
    }
}
