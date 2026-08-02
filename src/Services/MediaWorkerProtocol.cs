using System.Buffers.Binary;
using System.Text;
using NowPlaying.NET.Models;

namespace NowPlaying.NET.Services;

internal enum MediaWorkerMessageType : byte
{
    Ready = 1,
    State = 2,
    Artwork = 3,
    Control = 4,
    Seek = 5,
    Response = 6
}

/// <summary>
/// Versioned, length-prefixed binary protocol used only by the supervised
/// parent process and its media worker. The standard input/output handles are
/// private anonymous pipes created by Process, so no discovery or named-pipe
/// endpoint is required.
/// </summary>
internal static class MediaWorkerProtocol
{
    public const string WorkerArgument = "--media-worker";

    // "NPP1" in little-endian byte order.
    private const uint FrameMagic = 0x3150504E;
    private const byte ProtocolVersion = 1;
    private const int HeaderSize = 10;
    private const int MaxFramePayloadBytes = 24 * 1024 * 1024;
    private const int MaxArtworkBytes = 20 * 1024 * 1024;
    private const int MaxStringBytes = 1024 * 1024;

    public static async ValueTask WriteMessageAsync(
        Stream output,
        MediaWorkerMessage message,
        CancellationToken cancellationToken)
    {
        if (message.Type == MediaWorkerMessageType.Artwork)
        {
            await WriteArtworkMessageAsync(output, message, cancellationToken);
            return;
        }

        using var payloadStream = new MemoryStream();
        using (var writer = new BinaryWriter(payloadStream, Encoding.UTF8, leaveOpen: true))
        {
            WritePayload(writer, message);
            writer.Flush();
        }

        var payloadLength = checked((int)payloadStream.Length);
        if (payloadLength > MaxFramePayloadBytes)
        {
            throw new InvalidDataException($"Media worker frame is too large: {payloadLength} bytes.");
        }

        var header = CreateHeader(message.Type, payloadLength);

        await output.WriteAsync(header, cancellationToken);
        if (payloadLength > 0)
        {
            await output.WriteAsync(
                payloadStream.GetBuffer().AsMemory(0, payloadLength),
                cancellationToken);
        }

        await output.FlushAsync(cancellationToken);
    }

    public static async ValueTask<MediaWorkerMessage?> ReadMessageAsync(
        Stream input,
        CancellationToken cancellationToken)
    {
        var header = new byte[HeaderSize];
        if (!await ReadExactlyAsync(input, header, allowCleanEndOfStream: true, cancellationToken))
        {
            return null;
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (magic != FrameMagic)
        {
            throw new InvalidDataException("Media worker frame has an invalid magic value.");
        }

        if (header[4] != ProtocolVersion)
        {
            throw new InvalidDataException($"Unsupported media worker protocol version: {header[4]}.");
        }

        var type = (MediaWorkerMessageType)header[5];
        if (!Enum.IsDefined(typeof(MediaWorkerMessageType), type))
        {
            throw new InvalidDataException($"Unknown media worker message type: {header[5]}.");
        }

        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(6, 4));
        if (payloadLength < 0 || payloadLength > MaxFramePayloadBytes)
        {
            throw new InvalidDataException($"Invalid media worker payload length: {payloadLength}.");
        }

        if (type == MediaWorkerMessageType.Artwork)
        {
            return await ReadArtworkMessageAsync(input, payloadLength, cancellationToken);
        }

        var payload = GC.AllocateUninitializedArray<byte>(payloadLength);
        if (payloadLength > 0)
        {
            await ReadExactlyAsync(input, payload, allowCleanEndOfStream: false, cancellationToken);
        }

        using var payloadStream = new MemoryStream(payload, writable: false);
        using var reader = new BinaryReader(payloadStream, Encoding.UTF8, leaveOpen: false);
        var message = ReadPayload(reader, type);

        if (payloadStream.Position != payloadStream.Length)
        {
            throw new InvalidDataException("Media worker frame contains trailing payload bytes.");
        }

        return message;
    }

    private static async ValueTask WriteArtworkMessageAsync(
        Stream output,
        MediaWorkerMessage message,
        CancellationToken cancellationToken)
    {
        var contentTypeBytes = message.ContentType is null
            ? null
            : Encoding.UTF8.GetBytes(message.ContentType);
        if (contentTypeBytes is { Length: > MaxStringBytes })
        {
            throw new InvalidDataException(
                $"Media worker content type is too large: {contentTypeBytes.Length} bytes.");
        }

        var artworkBytes = message.ArtworkBytes;
        if (artworkBytes is { Length: > MaxArtworkBytes })
        {
            throw new InvalidDataException(
                $"Media worker artwork is too large: {artworkBytes.Length} bytes.");
        }

        var contentTypeLength = contentTypeBytes?.Length ?? -1;
        var artworkLength = artworkBytes?.Length ?? -1;
        var payloadLength = checked(
            sizeof(int)
            + Math.Max(0, contentTypeLength)
            + sizeof(int)
            + Math.Max(0, artworkLength));
        var header = CreateHeader(MediaWorkerMessageType.Artwork, payloadLength);

        await output.WriteAsync(header, cancellationToken);
        await WriteInt32Async(output, contentTypeLength, cancellationToken);
        if (contentTypeBytes is { Length: > 0 })
        {
            await output.WriteAsync(contentTypeBytes, cancellationToken);
        }

        await WriteInt32Async(output, artworkLength, cancellationToken);
        if (artworkBytes is { Length: > 0 })
        {
            await output.WriteAsync(artworkBytes, cancellationToken);
        }

        await output.FlushAsync(cancellationToken);
    }

    private static async ValueTask<MediaWorkerMessage> ReadArtworkMessageAsync(
        Stream input,
        int payloadLength,
        CancellationToken cancellationToken)
    {
        var remaining = payloadLength;
        var contentTypeLengthResult = await ReadLengthAsync(
            input,
            remaining,
            MaxStringBytes,
            "content type",
            cancellationToken);
        var contentTypeLength = contentTypeLengthResult.Length;
        remaining = contentTypeLengthResult.Remaining;
        string? contentType = null;
        if (contentTypeLength >= 0)
        {
            var contentTypeBytes = GC.AllocateUninitializedArray<byte>(contentTypeLength);
            if (contentTypeLength > 0)
            {
                await ReadExactlyAsync(
                    input,
                    contentTypeBytes,
                    allowCleanEndOfStream: false,
                    cancellationToken);
            }

            remaining -= contentTypeLength;
            contentType = Encoding.UTF8.GetString(contentTypeBytes);
        }

        var artworkLengthResult = await ReadLengthAsync(
            input,
            remaining,
            MaxArtworkBytes,
            "artwork",
            cancellationToken);
        var artworkLength = artworkLengthResult.Length;
        remaining = artworkLengthResult.Remaining;
        byte[]? artworkBytes = null;
        if (artworkLength >= 0)
        {
            artworkBytes = GC.AllocateUninitializedArray<byte>(artworkLength);
            if (artworkLength > 0)
            {
                await ReadExactlyAsync(
                    input,
                    artworkBytes,
                    allowCleanEndOfStream: false,
                    cancellationToken);
            }

            remaining -= artworkLength;
        }

        if (remaining != 0)
        {
            throw new InvalidDataException(
                $"Artwork frame contains {remaining} trailing payload bytes.");
        }

        return new MediaWorkerMessage(
            MediaWorkerMessageType.Artwork,
            ContentType: contentType,
            ArtworkBytes: artworkBytes);
    }

    private static byte[] CreateHeader(MediaWorkerMessageType type, int payloadLength)
    {
        var header = new byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), FrameMagic);
        header[4] = ProtocolVersion;
        header[5] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(6, 4), payloadLength);
        return header;
    }

    private static async ValueTask WriteInt32Async(
        Stream output,
        int value,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        await output.WriteAsync(buffer, cancellationToken);
    }

    private static async ValueTask<(int Length, int Remaining)> ReadLengthAsync(
        Stream input,
        int remaining,
        int maximum,
        string fieldName,
        CancellationToken cancellationToken)
    {
        if (remaining < sizeof(int))
        {
            throw new InvalidDataException($"Artwork frame has no {fieldName} length.");
        }

        var buffer = new byte[sizeof(int)];
        await ReadExactlyAsync(input, buffer, allowCleanEndOfStream: false, cancellationToken);
        remaining -= sizeof(int);
        var length = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        if (length < -1 || length > maximum || length > remaining)
        {
            throw new InvalidDataException($"Invalid media worker {fieldName} length: {length}.");
        }

        return (length, remaining);
    }

    private static void WritePayload(BinaryWriter writer, MediaWorkerMessage message)
    {
        switch (message.Type)
        {
            case MediaWorkerMessageType.Ready:
                break;

            case MediaWorkerMessageType.State:
                WriteState(writer, message.State
                    ?? throw new InvalidDataException("State frame has no state payload."));
                break;

            case MediaWorkerMessageType.Control:
                writer.Write(message.RequestId);
                WriteString(writer, message.Command
                    ?? throw new InvalidDataException("Control frame has no command."));
                break;

            case MediaWorkerMessageType.Seek:
                writer.Write(message.RequestId);
                writer.Write(message.PositionMs
                    ?? throw new InvalidDataException("Seek frame has no position."));
                break;

            case MediaWorkerMessageType.Response:
                writer.Write(message.RequestId);
                writer.Write(message.Accepted);
                break;

            default:
                throw new InvalidDataException($"Unknown media worker message type: {message.Type}.");
        }
    }

    private static MediaWorkerMessage ReadPayload(
        BinaryReader reader,
        MediaWorkerMessageType type)
    {
        return type switch
        {
            MediaWorkerMessageType.Ready => new MediaWorkerMessage(type),
            MediaWorkerMessageType.State => new MediaWorkerMessage(type, State: ReadState(reader)),
            MediaWorkerMessageType.Control => new MediaWorkerMessage(
                type,
                RequestId: reader.ReadInt64(),
                Command: ReadRequiredString(reader, "control command")),
            MediaWorkerMessageType.Seek => new MediaWorkerMessage(
                type,
                RequestId: reader.ReadInt64(),
                PositionMs: reader.ReadInt64()),
            MediaWorkerMessageType.Response => new MediaWorkerMessage(
                type,
                RequestId: reader.ReadInt64(),
                Accepted: reader.ReadBoolean()),
            _ => throw new InvalidDataException($"Unknown media worker message type: {type}.")
        };
    }

    private static void WriteState(BinaryWriter writer, MediaState state)
    {
        writer.Write(state.Revision);
        writer.Write(state.IsAvailable);
        WriteString(writer, state.SourceAppId);
        WriteString(writer, state.Title);
        WriteString(writer, state.Artist);
        WriteString(writer, state.Album);
        WriteString(writer, state.PlaybackStatus);
        writer.Write(state.IsPlaying);
        writer.Write(state.PositionMs);
        writer.Write(state.DurationMs);
        writer.Write(state.CanPlay);
        writer.Write(state.CanPause);
        writer.Write(state.CanPrevious);
        writer.Write(state.CanNext);
        writer.Write(state.CanSeek);
        WriteString(writer, state.ArtworkUrl);
    }

    private static MediaState ReadState(BinaryReader reader)
    {
        return new MediaState(
            Revision: reader.ReadInt64(),
            IsAvailable: reader.ReadBoolean(),
            SourceAppId: ReadRequiredString(reader, "source application id"),
            Title: ReadRequiredString(reader, "title"),
            Artist: ReadRequiredString(reader, "artist"),
            Album: ReadRequiredString(reader, "album"),
            PlaybackStatus: ReadRequiredString(reader, "playback status"),
            IsPlaying: reader.ReadBoolean(),
            PositionMs: reader.ReadInt64(),
            DurationMs: reader.ReadInt64(),
            CanPlay: reader.ReadBoolean(),
            CanPause: reader.ReadBoolean(),
            CanPrevious: reader.ReadBoolean(),
            CanNext: reader.ReadBoolean(),
            CanSeek: reader.ReadBoolean(),
            ArtworkUrl: ReadRequiredString(reader, "artwork URL"));
    }

    private static void WriteString(BinaryWriter writer, string? value)
    {
        if (value is null)
        {
            writer.Write(-1);
            return;
        }

        var byteCount = Encoding.UTF8.GetByteCount(value);
        if (byteCount > MaxStringBytes)
        {
            throw new InvalidDataException($"Media worker string is too large: {byteCount} bytes.");
        }

        writer.Write(byteCount);
        if (byteCount == 0)
        {
            return;
        }

        writer.Write(Encoding.UTF8.GetBytes(value));
    }

    private static string? ReadString(BinaryReader reader)
    {
        var byteCount = reader.ReadInt32();
        if (byteCount == -1)
        {
            return null;
        }

        if (byteCount < 0 || byteCount > MaxStringBytes)
        {
            throw new InvalidDataException($"Invalid media worker string length: {byteCount}.");
        }

        var bytes = reader.ReadBytes(byteCount);
        if (bytes.Length != byteCount)
        {
            throw new EndOfStreamException("Media worker string payload ended unexpectedly.");
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static string ReadRequiredString(BinaryReader reader, string fieldName)
    {
        return ReadString(reader)
               ?? throw new InvalidDataException($"Media worker {fieldName} is null.");
    }

    private static async ValueTask<bool> ReadExactlyAsync(
        Stream input,
        Memory<byte> buffer,
        bool allowCleanEndOfStream,
        CancellationToken cancellationToken)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await input.ReadAsync(buffer[totalRead..], cancellationToken);
            if (read == 0)
            {
                if (allowCleanEndOfStream && totalRead == 0)
                {
                    return false;
                }

                throw new EndOfStreamException("Media worker pipe ended in the middle of a frame.");
            }

            totalRead += read;
        }

        return true;
    }
}

internal sealed record MediaWorkerMessage(
    MediaWorkerMessageType Type,
    long RequestId = 0,
    string? Command = null,
    long? PositionMs = null,
    bool Accepted = false,
    MediaState? State = null,
    string? ContentType = null,
    byte[]? ArtworkBytes = null);
