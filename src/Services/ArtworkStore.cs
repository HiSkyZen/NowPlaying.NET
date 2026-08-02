using System.Security.Cryptography;

namespace NowPlaying.NET.Services;

public sealed class ArtworkStore
{
    private readonly object _gate = new();
    private byte[]? _bytes;
    private string _contentType = "image/jpeg";
    private string _etag = "empty";

    public string Set(byte[]? bytes, string? declaredContentType)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return Clear();
        }

        var contentType = DetectSafeRasterContentType(bytes, declaredContentType);
        if (contentType is null)
        {
            return Clear();
        }

        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..16];

        lock (_gate)
        {
            if (_etag != hash)
            {
                _bytes = bytes;
                _contentType = contentType;
                _etag = hash;
            }

            return _etag;
        }
    }

    public ArtworkSnapshot Get()
    {
        lock (_gate)
        {
            return new ArtworkSnapshot(_bytes, _contentType, _etag);
        }
    }

    private string Clear()
    {
        lock (_gate)
        {
            _bytes = null;
            _contentType = "image/jpeg";
            _etag = "empty";
            return _etag;
        }
    }

    private static string? DetectSafeRasterContentType(ReadOnlySpan<byte> bytes, string? declaredContentType)
    {
        string? detected = null;

        if (bytes.Length >= 8
            && bytes[0] == 0x89
            && bytes[1] == 0x50
            && bytes[2] == 0x4E
            && bytes[3] == 0x47
            && bytes[4] == 0x0D
            && bytes[5] == 0x0A
            && bytes[6] == 0x1A
            && bytes[7] == 0x0A)
        {
            detected = "image/png";
        }
        else if (bytes.Length >= 3
                 && bytes[0] == 0xFF
                 && bytes[1] == 0xD8
                 && bytes[2] == 0xFF)
        {
            detected = "image/jpeg";
        }
        else if (bytes.Length >= 6
                 && bytes[0] == (byte)'G'
                 && bytes[1] == (byte)'I'
                 && bytes[2] == (byte)'F'
                 && bytes[3] == (byte)'8'
                 && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9')
                 && bytes[5] == (byte)'a')
        {
            detected = "image/gif";
        }
        else if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            detected = "image/bmp";
        }
        else if (bytes.Length >= 12
                 && bytes[0] == (byte)'R'
                 && bytes[1] == (byte)'I'
                 && bytes[2] == (byte)'F'
                 && bytes[3] == (byte)'F'
                 && bytes[8] == (byte)'W'
                 && bytes[9] == (byte)'E'
                 && bytes[10] == (byte)'B'
                 && bytes[11] == (byte)'P')
        {
            detected = "image/webp";
        }

        if (detected is null)
        {
            return null;
        }

        // GSMTC providers are not consistent about ContentType. Some return
        // application/octet-stream, a generic image/* value, or an incorrect
        // image subtype even though the payload is a valid raster image. The
        // payload signature is therefore authoritative. We always serve the
        // detected safe MIME type instead of trusting or requiring the declared
        // value to match.
        _ = declaredContentType;
        return detected;
    }
}

public sealed record ArtworkSnapshot(byte[]? Bytes, string ContentType, string ETag);
