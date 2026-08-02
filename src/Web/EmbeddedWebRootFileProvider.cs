using System.Reflection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace NowPlaying.NET.Web;

/// <summary>
/// Exposes the web client directly from manifest resources embedded in the
/// application assembly. No physical wwwroot directory is required at runtime.
/// </summary>
internal sealed class EmbeddedWebRootFileProvider : IFileProvider
{
    private const string ResourcePrefix = "NowPlaying.NET.WebRoot/";

    private readonly Assembly _assembly;
    private readonly IReadOnlyDictionary<string, EmbeddedFileEntry> _files;
    private readonly DateTimeOffset _lastModified;

    public EmbeddedWebRootFileProvider(Assembly assembly)
    {
        _assembly = assembly ?? throw new ArgumentNullException(nameof(assembly));
        _lastModified = GetAssemblyLastModified(assembly);

        var files = new Dictionary<string, EmbeddedFileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var requestPath = resourceName[ResourcePrefix.Length..].Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(requestPath))
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                continue;
            }

            files[requestPath] = new EmbeddedFileEntry(
                requestPath,
                resourceName,
                stream.Length);
        }

        if (!files.ContainsKey("index.html"))
        {
            throw new InvalidOperationException(
                "Embedded web resources are missing. Ensure wwwroot files are declared as EmbeddedResource items.");
        }

        _files = files;
    }

    public IFileInfo GetFileInfo(string subpath)
    {
        var normalizedPath = NormalizeSubpath(subpath);
        if (normalizedPath is not null && _files.TryGetValue(normalizedPath, out var entry))
        {
            return new EmbeddedResourceFileInfo(_assembly, entry, _lastModified);
        }

        return new NotFoundFileInfo(Path.GetFileName(normalizedPath ?? subpath ?? string.Empty));
    }

    public IDirectoryContents GetDirectoryContents(string subpath)
    {
        // Directory browsing is intentionally unsupported. StaticFileMiddleware
        // only receives concrete embedded asset paths from this provider.
        return NotFoundDirectoryContents.Singleton;
    }

    public IChangeToken Watch(string filter) => NullChangeToken.Singleton;

    private static string? NormalizeSubpath(string? subpath)
    {
        if (string.IsNullOrWhiteSpace(subpath))
        {
            return null;
        }

        var normalized = subpath.Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0 || normalized.IndexOf('\0') >= 0)
        {
            return null;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
        {
            return null;
        }

        return string.Join('/', segments);
    }

    private static DateTimeOffset GetAssemblyLastModified(Assembly assembly)
    {
        try
        {
            if (!string.IsNullOrEmpty(assembly.Location))
            {
                return File.GetLastWriteTimeUtc(assembly.Location);
            }
        }
        catch (Exception exception) when (exception is IOException
                                           or UnauthorizedAccessException
                                           or NotSupportedException)
        {
            // Single-file and unusual hosting environments may not expose a
            // physical assembly path. Process start time is a safe cache stamp.
        }

        return DateTimeOffset.UtcNow;
    }

    private sealed record EmbeddedFileEntry(
        string RequestPath,
        string ResourceName,
        long Length);

    private sealed class EmbeddedResourceFileInfo : IFileInfo
    {
        private readonly Assembly _assembly;
        private readonly EmbeddedFileEntry _entry;

        public EmbeddedResourceFileInfo(
            Assembly assembly,
            EmbeddedFileEntry entry,
            DateTimeOffset lastModified)
        {
            _assembly = assembly;
            _entry = entry;
            LastModified = lastModified;
        }

        public bool Exists => true;
        public long Length => _entry.Length;
        public string? PhysicalPath => null;
        public string Name => Path.GetFileName(_entry.RequestPath);
        public DateTimeOffset LastModified { get; }
        public bool IsDirectory => false;

        public Stream CreateReadStream()
        {
            return _assembly.GetManifestResourceStream(_entry.ResourceName)
                   ?? throw new FileNotFoundException(
                       "The embedded web resource could not be opened.",
                       _entry.ResourceName);
        }
    }
}
