namespace NowPlaying.NET.Models;

/// <summary>
/// Stable envelope for native and third-party clients. The existing /api/state
/// route remains unchanged for the web client.
/// </summary>
public sealed record ApiV1StateResponse(
    int ApiVersion,
    long ServerTimeMs,
    MediaState State);
