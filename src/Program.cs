using System.Threading.RateLimiting;
using System.Windows.Forms;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.StaticFiles;
using NowPlaying.NET.Models;
using NowPlaying.NET.Security;
using NowPlaying.NET.Services;
using NowPlaying.NET.Tray;
using NowPlaying.NET.Web;

namespace NowPlaying.NET;

internal static class Program
{
    private const string ApiReadRatePolicy = "api-read";
    private const string ApiWriteRatePolicy = "api-write";
    private const string WebSocketRatePolicy = "websocket";

    [STAThread]
    private static int Main(string[] args)
    {
        if (MediaWorkerHost.IsWorkerProcess(args))
        {
            return MediaWorkerHost.RunAsync(args).GetAwaiter().GetResult();
        }

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var debugLogBuffer = new DebugLogBuffer();
        var builder = WebApplication.CreateBuilder(args);
        var listenUrl = builder.Configuration["NowPlaying:ListenUrl"] ?? "http://0.0.0.0:9864";
        var demoMode = builder.Configuration.GetValue("NowPlaying:DemoMode", false)
                       || args.Any(arg => string.Equals(arg, "--demo", StringComparison.OrdinalIgnoreCase));

#if DEBUG
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddProvider(debugLogBuffer);
#endif

        builder.WebHost.UseUrls(listenUrl);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 16 * 1024;
            options.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        });

        builder.Services.Configure<JsonOptions>(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        });
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(ApiReadRatePolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    GetClientPartitionKey(context),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 120,
                        Window = TimeSpan.FromSeconds(10),
                        QueueLimit = 0,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        AutoReplenishment = true
                    }));
            options.AddPolicy(ApiWriteRatePolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    GetClientPartitionKey(context),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30,
                        Window = TimeSpan.FromSeconds(10),
                        QueueLimit = 0,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        AutoReplenishment = true
                    }));
            options.AddPolicy(WebSocketRatePolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    GetClientPartitionKey(context),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 12,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        AutoReplenishment = true
                    }));
        });

        builder.Services.AddSingleton<MediaStateStore>();
        builder.Services.AddSingleton<ArtworkStore>();
        builder.Services.AddSingleton<WebSocketHub>();
        builder.Services.AddHostedService<StateBroadcastWorker>();

        if (demoMode)
        {
            builder.Services.AddSingleton<DemoMediaWorker>();
            builder.Services.AddSingleton<IMediaController>(sp => sp.GetRequiredService<DemoMediaWorker>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<DemoMediaWorker>());
        }
        else
        {
            // Windows.Media.MediaControl.dll can terminate its caller with an
            // uncatchable native access violation. Keep every GSMTC/WinRT
            // object in a supervised child process so the tray and HTTP server
            // remain available while only the media collector is restarted.
            builder.Services.AddSingleton<IsolatedWindowsMediaSessionWorker>();
            builder.Services.AddSingleton<IMediaController>(
                sp => sp.GetRequiredService<IsolatedWindowsMediaSessionWorker>());
            builder.Services.AddHostedService(
                sp => sp.GetRequiredService<IsolatedWindowsMediaSessionWorker>());
        }

        var app = builder.Build();
        ConfigureHttpPipeline(app);

        try
        {
            app.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"NowPlaying.NET 서버를 시작할 수 없습니다.\n\n{ex.Message}",
                "NowPlaying.NET",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return 1;
        }

        app.Logger.LogInformation(
            "NowPlaying.NET listening on {ListenUrl} ({Mode})",
            listenUrl,
            demoMode ? "demo" : "Windows GSMTC");

        using var trayContext = new TrayApplicationContext(listenUrl, debugLogBuffer);
        using var stoppingRegistration = app.Lifetime.ApplicationStopping.Register(trayContext.RequestExit);

        try
        {
            Application.Run(trayContext);
        }
        finally
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                app.StopAsync(stopTimeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                app.Logger.LogWarning("Timed out while stopping the web server.");
            }
            finally
            {
                app.DisposeAsync().AsTask().GetAwaiter().GetResult();
                debugLogBuffer.Dispose();
            }
        }

        return 0;
    }

    private static void ConfigureHttpPipeline(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            AddSecurityHeaders(context.Response);

            if (IsProtectedRequestPath(context.Request.Path)
                && !BrowserRequestGuard.IsTrusted(context, out var rejectionReason))
            {
                app.Logger.LogDebug(
                    "Rejected {Method} {Path} from {RemoteAddress}: {Reason}",
                    context.Request.Method,
                    context.Request.Path,
                    context.Connection.RemoteIpAddress,
                    rejectionReason);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("Forbidden", context.RequestAborted);
                return;
            }

            await next();
        });

        var contentTypes = CreateStaticContentTypeProvider();
        var embeddedWebRoot = new EmbeddedWebRootFileProvider(typeof(Program).Assembly);

        // Resolve only the root URL to the embedded index document. No physical
        // web root, directory browsing, or SPA fallback is involved.
        app.Use(async (context, next) =>
        {
            var originalPath = context.Request.Path;
            if (!originalPath.HasValue || originalPath == "/")
            {
                context.Request.Path = "/index.html";
            }

            try
            {
                await next();
            }
            finally
            {
                context.Request.Path = originalPath;
            }
        });

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = embeddedWebRoot,
            ContentTypeProvider = contentTypes,
            ServeUnknownFileTypes = false,
            OnPrepareResponse = context =>
            {
                if (context.File.Name is "index.html" or "app.js" or "app.css" or "manifest.webmanifest")
                {
                    context.Context.Response.Headers.CacheControl = "no-cache";
                }
            }
        });
        app.UseRouting();
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20)
        });
        app.UseRateLimiter();

        // Existing web-client API. Do not change these routes or response shapes.
        app.MapGet("/api/state", (HttpContext context, MediaStateStore store) =>
        {
            SetNoStore(context);
            return Results.Ok(store.Current);
        }).RequireRateLimiting(ApiReadRatePolicy);

        app.MapGet("/api/artwork", GetArtwork)
            .RequireRateLimiting(ApiReadRatePolicy);
        app.MapPost("/api/control/{command}", ExecuteControl)
            .RequireRateLimiting(ApiWriteRatePolicy);
        app.MapPost("/api/seek", ExecuteSeek)
            .RequireRateLimiting(ApiWriteRatePolicy);

        // Versioned API for the native client and future clients.
        app.MapGet("/api/v1", (HttpContext context) =>
        {
            SetNoStore(context);
            return Results.Ok(new
            {
                name = "OpenTwomon Now Playing",
                apiVersion = 1,
                state = "/api/v1/state",
                artwork = "/api/v1/artwork",
                control = "/api/v1/control/{command}",
                seek = "/api/v1/seek",
                webSocket = "/ws"
            });
        }).RequireRateLimiting(ApiReadRatePolicy);

        app.MapGet("/api/v1/health", (HttpContext context) =>
        {
            SetNoStore(context);
            return Results.Ok(new
            {
                status = "ok",
                apiVersion = 1,
                serverTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
        }).RequireRateLimiting(ApiReadRatePolicy);

        app.MapGet("/api/v1/state", (HttpContext context, MediaStateStore store) =>
        {
            SetNoStore(context);
            return Results.Ok(new ApiV1StateResponse(
                ApiVersion: 1,
                ServerTimeMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                State: store.Current));
        }).RequireRateLimiting(ApiReadRatePolicy);

        app.MapGet("/api/v1/artwork", GetArtwork)
            .RequireRateLimiting(ApiReadRatePolicy);
        app.MapPost("/api/v1/control/{command}", ExecuteControl)
            .RequireRateLimiting(ApiWriteRatePolicy);
        app.MapPost("/api/v1/seek", ExecuteSeek)
            .RequireRateLimiting(ApiWriteRatePolicy);

        app.Map("/ws", async (HttpContext context, WebSocketHub hub, MediaStateStore store) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var socket = await context.WebSockets.AcceptWebSocketAsync();
            await hub.AcceptAsync(socket, store.Current, context.RequestAborted);
        }).RequireRateLimiting(WebSocketRatePolicy);

    }

    private static FileExtensionContentTypeProvider CreateStaticContentTypeProvider()
    {
        var provider = new FileExtensionContentTypeProvider();
        provider.Mappings.Clear();
        provider.Mappings[".html"] = "text/html";
        provider.Mappings[".css"] = "text/css";
        provider.Mappings[".js"] = "text/javascript";
        provider.Mappings[".webmanifest"] = "application/manifest+json";
        provider.Mappings[".ico"] = "image/x-icon";
        provider.Mappings[".png"] = "image/png";
        provider.Mappings[".svg"] = "image/svg+xml";
        return provider;
    }

    private static void AddSecurityHeaders(HttpResponse response)
    {
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
        response.Headers["Content-Security-Policy"] =
            "default-src 'self'; "
            + "script-src 'self'; "
            + "style-src 'self' 'unsafe-inline'; "
            + "img-src 'self' data: blob:; "
            + "connect-src 'self' ws: wss:; "
            + "manifest-src 'self'; "
            + "object-src 'none'; "
            + "base-uri 'none'; "
            + "frame-ancestors 'none'; "
            + "form-action 'none'";
    }

    private static bool IsProtectedRequestPath(PathString path)
    {
        return path.StartsWithSegments("/api") || path.StartsWithSegments("/ws");
    }

    private static string GetClientPartitionKey(HttpContext context)
    {
        return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    private static void SetNoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers.Expires = "0";
    }

    private static IResult GetArtwork(HttpContext context, ArtworkStore artworkStore)
    {
        var artwork = artworkStore.Get();
        if (artwork.Bytes is null)
        {
            return Results.NotFound();
        }

        context.Response.Headers.ETag = $"\"{artwork.ETag}\"";
        context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
        return Results.Bytes(artwork.Bytes, artwork.ContentType);
    }

    private static async Task<IResult> ExecuteControl(
        string command,
        IMediaController controller,
        CancellationToken cancellationToken)
    {
        var accepted = await controller.ExecuteAsync(command, cancellationToken);
        return accepted ? Results.NoContent() : Results.BadRequest();
    }

    private static async Task<IResult> ExecuteSeek(
        SeekRequest request,
        IMediaController controller,
        CancellationToken cancellationToken)
    {
        var accepted = await controller.SeekAsync(request.PositionMs, cancellationToken);
        return accepted ? Results.NoContent() : Results.BadRequest();
    }
}
