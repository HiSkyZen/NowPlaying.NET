using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace NowPlaying.NET.Tray;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly string _listenUrl;
    private readonly string _browserUrl;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _startupItem;
    private readonly Icon _icon;
    private readonly Control _dispatcher;
    private bool _exiting;
    private bool _resourcesDisposed;

#if DEBUG
    private readonly DebugLogBuffer _debugLogBuffer;
    private DebugLogWindow? _debugLogWindow;
#endif

    public TrayApplicationContext(string listenUrl, DebugLogBuffer debugLogBuffer)
    {
        _listenUrl = listenUrl;
        _browserUrl = BuildBrowserUrl(listenUrl);
        _icon = AppIcon.Load();
        _dispatcher = new Control();
        _dispatcher.CreateControl();

#if DEBUG
        _debugLogBuffer = debugLogBuffer;
#endif

        _menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("플레이어 열기", null, (_, _) => OpenPlayer())
        {
            Font = new Font(SystemFonts.MenuFont, FontStyle.Bold)
        };
        _menu.Items.Add(openItem);
        _menu.Items.Add(new ToolStripSeparator());

#if DEBUG
        _menu.Items.Add(new ToolStripMenuItem("로그", null, (_, _) => ShowLogs()));
#endif

        _menu.Items.Add(new ToolStripMenuItem("정보", null, (_, _) => ShowAbout()));

        _startupItem = new ToolStripMenuItem("시작 시 실행")
        {
            CheckOnClick = false
        };
        _startupItem.Click += (_, _) => ToggleStartup();
        RefreshStartupState();
        _menu.Items.Add(_startupItem);

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("종료", null, (_, _) => RequestExit()));

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "NowPlaying.NET",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => OpenPlayer();
    }

    public void RequestExit()
    {
        if (_dispatcher.IsDisposed)
        {
            return;
        }

        if (_dispatcher.InvokeRequired)
        {
            _dispatcher.BeginInvoke((Action)RequestExit);
            return;
        }

        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _notifyIcon.Visible = false;
#if DEBUG
        _debugLogWindow?.Shutdown();
#endif
        ExitThread();
    }

    protected override void ExitThreadCore()
    {
        if (!_resourcesDisposed)
        {
            _resourcesDisposed = true;
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _menu.Dispose();
            _dispatcher.Dispose();
            _icon.Dispose();
        }

        base.ExitThreadCore();
    }

    private void OpenPlayer()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _browserUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"플레이어를 열 수 없습니다.\n\n{ex.Message}",
                "NowPlaying.NET",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

#if DEBUG
    private void ShowLogs()
    {
        if (_debugLogWindow is null || _debugLogWindow.IsDisposed)
        {
            _debugLogWindow = new DebugLogWindow(_debugLogBuffer, _icon);
        }

        _debugLogWindow.Show();
        _debugLogWindow.WindowState = FormWindowState.Normal;
        _debugLogWindow.Activate();
    }
#endif

    private void ShowAbout()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "개발 빌드";
        MessageBox.Show(
            $"NowPlaying.NET {version}\n\nWindows 미디어 세션을 플레이어 형태로 제공합니다.\n서버: {_listenUrl}\n로컬 플레이어: {_browserUrl}",
            "NowPlaying.NET 정보",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private void ToggleStartup()
    {
        try
        {
            StartupRegistration.SetEnabled(!_startupItem.Checked);
            RefreshStartupState();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"시작 프로그램 설정을 변경할 수 없습니다.\n\n{ex.Message}",
                "NowPlaying.NET",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            RefreshStartupState();
        }
    }

    private void RefreshStartupState()
    {
        try
        {
            _startupItem.Checked = StartupRegistration.IsEnabled();
        }
        catch
        {
            _startupItem.Checked = false;
        }
    }

    private static string BuildBrowserUrl(string listenUrl)
    {
        var firstUrl = listenUrl
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "http://localhost:9864";

        if (!Uri.TryCreate(firstUrl, UriKind.Absolute, out var uri))
        {
            return "http://localhost:9864/";
        }

        var builder = new UriBuilder(uri)
        {
            Path = "/",
            Query = string.Empty,
            Fragment = string.Empty
        };

        if (builder.Host is "0.0.0.0" or "::" or "[::]" or "+" or "*")
        {
            builder.Host = "localhost";
        }

        return builder.Uri.AbsoluteUri;
    }
}
