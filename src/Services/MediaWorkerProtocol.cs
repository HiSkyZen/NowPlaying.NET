using System.Text.Json;
using System.Text.Json.Serialization;
using NowPlaying.NET.Models;

namespace NowPlaying.NET.Services;

internal static class MediaWorkerProtocol
{
    public const string WorkerArgument = "--media-worker";
    public const string Ready = "ready";
    public const string State = "state";
    public const string Artwork = "artwork";
    public const string Control = "control";
    public const string Seek = "seek";
    public const string Response = "response";

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

internal sealed record MediaWorkerMessage(
    string Type,
    long RequestId = 0,
    string? Command = null,
    long? PositionMs = null,
    bool Accepted = false,
    MediaState? State = null,
    string? ContentType = null,
    string? ArtworkBase64 = null);
