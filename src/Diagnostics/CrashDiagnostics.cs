using System.Runtime.CompilerServices;
using System.Text;

namespace NowPlaying.NET.Diagnostics;

/// <summary>
/// Records managed terminal failures without changing Program.cs.
/// Native STATUS_FAIL_FAST_EXCEPTION failures bypass managed handlers, so the
/// accompanying WER LocalDumps script remains the authoritative diagnostic aid.
/// </summary>
internal static class CrashDiagnostics
{
    private const long MaxLogBytes = 2 * 1024 * 1024;
    private static readonly object Gate = new();
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NowPlaying.NET",
        "Logs");
    private static readonly string LogPath = Path.Combine(LogDirectory, "crash.log");

    [ModuleInitializer]
    internal static void Initialize()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Write("UnhandledException", args.ExceptionObject, args.IsTerminating);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Write("UnobservedTaskException", args.Exception, isTerminating: false);
            args.SetObserved();
        };
    }

    private static void Write(string source, object? exception, bool isTerminating)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(LogDirectory);
                RotateIfRequired();

                var builder = new StringBuilder();
                builder.AppendLine("============================================================");
                builder.AppendLine($"TimeUtc: {DateTimeOffset.UtcNow:O}");
                builder.AppendLine($"Source: {source}");
                builder.AppendLine($"Terminating: {isTerminating}");
                builder.AppendLine($"Process: {Environment.ProcessPath}");
                builder.AppendLine($"Runtime: {Environment.Version}");
                builder.AppendLine(exception?.ToString() ?? "<null>");

                File.AppendAllText(LogPath, builder.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // Diagnostics must never become a secondary crash source.
        }
    }

    private static void RotateIfRequired()
    {
        if (!File.Exists(LogPath) || new FileInfo(LogPath).Length < MaxLogBytes)
        {
            return;
        }

        var backupPath = LogPath + ".1";
        File.Move(LogPath, backupPath, overwrite: true);
    }
}
