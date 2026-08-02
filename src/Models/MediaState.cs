namespace NowPlaying.NET.Models;

public sealed record MediaState(
    long Revision,
    bool IsAvailable,
    string SourceAppId,
    string Title,
    string Artist,
    string Album,
    string PlaybackStatus,
    bool IsPlaying,
    long PositionMs,
    long DurationMs,
    bool CanPlay,
    bool CanPause,
    bool CanPrevious,
    bool CanNext,
    bool CanSeek,
    string ArtworkUrl)
{
    public static MediaState Empty(long revision = 0) => new(
        Revision: revision,
        IsAvailable: false,
        SourceAppId: string.Empty,
        Title: "재생 중인 미디어가 없습니다",
        Artist: "PC에서 음악을 재생하면 여기에 표시됩니다",
        Album: string.Empty,
        PlaybackStatus: "closed",
        IsPlaying: false,
        PositionMs: 0,
        DurationMs: 0,
        CanPlay: false,
        CanPause: false,
        CanPrevious: false,
        CanNext: false,
        CanSeek: false,
        ArtworkUrl: "/assets/placeholder.svg");
}
