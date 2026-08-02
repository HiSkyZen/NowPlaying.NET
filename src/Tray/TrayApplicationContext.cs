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
    private readonly Font _openItemFont;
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

        // Force a real HWND to be created on the STA thread. RequestExit can
        // then reliably marshal host-stop callbacks to the WinForms UI loop.
        _dispatcher = new Control();
        _ = _dispatcher.Handle;

#if DEBUG
        _debugLogBuffer = debugLogBuffer;
#endif

        _menu = new ContextMenuStrip();
        _openItemFont = new Font(SystemFonts.MenuFont, FontStyle.Bold);

        var openItem = new ToolStripMenuItem("플레이어 열기", null, OnOpenPlayer)
        {
            Font = _openItemFont
        };
        _menu.Items.Add(openItem);
        _menu.Items.Add(new ToolStripSeparator());

#if DEBUG
        _menu.Items.Add(new ToolStripMenuItem("로그", null, OnShowLogs));
#endif

        _menu.Items.Add(new ToolStripMenuItem("정보", null, OnShowAbout));

        _startupItem = new ToolStripMenuItem("시작 시 실행")
        {
            CheckOnClick = false
        };
        _startupItem.Click += OnToggleStartup;
        RefreshStartupState();
        _menu.Items.Add(_startupItem);

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("종료", null, OnExit));

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "NowPlaying.NET",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += OnNotifyIconDoubleClick;
    }

    public void RequestExit()
    {
        if (_resourcesDisposed || _dispatcher.IsDisposed)
        {
            return;
        }

        if (_dispatcher.InvokeRequired)
        {
            try
            {
                _dispatcher.BeginInvoke((Action)RequestExit);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // The UI message loop is already being torn down.
            }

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

            _notifyIcon.DoubleClick -= OnNotifyIconDoubleClick;
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip = null;
            _notifyIcon.Icon = null;
            _notifyIcon.Dispose();

            _startupItem.Click -= OnToggleStartup;
            _menu.Dispose();
            _dispatcher.Dispose();
            _openItemFont.Dispose();
            _icon.Dispose();
        }

        base.ExitThreadCore();
    }

    private void OnOpenPlayer(object? sender, EventArgs e) => OpenPlayer();

#if DEBUG
    private void OnShowLogs(object? sender, EventArgs e) => ShowLogs();
#endif

    private void OnShowAbout(object? sender, EventArgs e) => ShowAbout();
    private void OnToggleStartup(object? sender, EventArgs e) => ToggleStartup();
    private void OnExit(object? sender, EventArgs e) => RequestExit();
    private void OnNotifyIconDoubleClick(object? sender, EventArgs e) => OpenPlayer();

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
