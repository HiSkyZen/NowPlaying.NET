using System.Drawing;
using System.Windows.Forms;

namespace NowPlaying.NET.Tray;

internal sealed class DebugLogWindow : Form
{
    private readonly DebugLogBuffer _buffer;
    private readonly TextBox _logTextBox;
    private readonly Icon _ownedIcon;
    private bool _allowClose;
    private bool _disposing;

    public DebugLogWindow(DebugLogBuffer buffer, Icon icon)
    {
        _buffer = buffer;
        _ownedIcon = (Icon)icon.Clone();
        Icon = _ownedIcon;
        Text = "NowPlaying.NET 로그";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(720, 420);
        Size = new Size(980, 620);
        ShowInTaskbar = true;

        _logTextBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = new Font(FontFamily.GenericMonospace, 9.0f),
            BackColor = Color.FromArgb(18, 22, 31),
            ForeColor = Color.Gainsboro,
            BorderStyle = BorderStyle.None
        };

        var copyButton = new Button
        {
            AutoSize = true,
            Text = "전체 복사"
        };
        copyButton.Click += (_, _) =>
        {
            if (_logTextBox.TextLength > 0)
            {
                Clipboard.SetText(_logTextBox.Text);
            }
        };

        var clearButton = new Button
        {
            AutoSize = true,
            Text = "지우기"
        };
        clearButton.Click += (_, _) => _buffer.Clear();

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 42,
            Padding = new Padding(8, 7, 8, 5),
            FlowDirection = FlowDirection.LeftToRight,
            BackColor = SystemColors.Control
        };
        toolbar.Controls.Add(copyButton);
        toolbar.Controls.Add(clearButton);

        Controls.Add(_logTextBox);
        Controls.Add(toolbar);

        _buffer.Changed += OnBufferChanged;
        RefreshContents();
    }

    public void Shutdown()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposing)
        {
            _disposing = true;
            _buffer.Changed -= OnBufferChanged;
            Icon = null;
            _ownedIcon.Dispose();
        }

        base.Dispose(disposing);
    }

    private void OnBufferChanged(object? sender, EventArgs e)
    {
        if (_disposing || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke((Action)RefreshContents);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // A buffer update raced with window teardown.
        }
    }

    private void RefreshContents()
    {
        if (_disposing || IsDisposed)
        {
            return;
        }

        _logTextBox.Lines = _buffer.Snapshot().ToArray();
        _logTextBox.SelectionStart = _logTextBox.TextLength;
        _logTextBox.ScrollToCaret();
    }
}
