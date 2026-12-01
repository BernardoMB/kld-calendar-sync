using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace KldSync.Tray;

/// <summary>
/// Small, persistent, always-on-top card in the bottom-right corner of the primary screen.
/// It never takes focus, has no taskbar button, and stays until the problem is fixed or the user dismisses it.
/// </summary>
internal sealed class AlertWindow : Form
{
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private readonly Label _title = new() { AutoSize = true };
    private readonly Label _text = new() { AutoSize = true };
    private readonly Label _since = new() { AutoSize = true };
    private readonly Button _settings = new() { Text = "Go to Settings", AutoSize = true, FlatStyle = FlatStyle.Flat };
    private readonly Button _dismiss = new() { Text = "Dismiss", AutoSize = true, FlatStyle = FlatStyle.Flat };
    private readonly System.Windows.Forms.Timer _keepOnTop = new() { Interval = 10_000 };
    private readonly Color _accent = Color.FromArgb(209, 52, 56);
    private readonly Color _border;

    public event Action? SettingsClicked;
    public event Action? DismissClicked;

    public AlertWindow()
    {
        var dark = IsDarkTheme();
        var back = dark ? Color.FromArgb(43, 43, 43) : Color.FromArgb(252, 252, 252);
        var fore = dark ? Color.FromArgb(240, 240, 240) : Color.FromArgb(32, 32, 32);
        var muted = dark ? Color.FromArgb(170, 170, 170) : Color.FromArgb(100, 100, 100);
        _border = dark ? Color.FromArgb(80, 80, 80) : Color.FromArgb(200, 200, 200);

        Text = "KLD Calendar Sync alert";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = back;
        ForeColor = fore;
        Font = new Font("Segoe UI", 9f);
        Padding = new Padding(16, 10, 10, 10); // left padding leaves room for the accent bar

        _title.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        _title.Text = "KLD Calendar Sync needs attention";
        _text.MaximumSize = new Size(340, 0);
        _since.ForeColor = muted;
        _since.Font = new Font("Segoe UI", 8f);

        foreach (var b in new[] { _settings, _dismiss })
        {
            b.FlatAppearance.BorderColor = _border;
            b.BackColor = dark ? Color.FromArgb(60, 60, 60) : Color.FromArgb(240, 240, 240);
            b.ForeColor = fore;
            b.Margin = new Padding(6, 2, 0, 0);
            b.Padding = new Padding(4, 0, 4, 0);
            b.Cursor = Cursors.Hand;
        }
        _settings.FlatAppearance.BorderColor = _accent;
        _settings.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        _settings.Click += (_, _) => SettingsClicked?.Invoke();
        _dismiss.Click += (_, _) => DismissClicked?.Invoke();

        var header = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        header.Controls.Add(new PictureBox { Image = new Icon(Helpers.AppIcon, 16, 16).ToBitmap(), SizeMode = PictureBoxSizeMode.CenterImage, Size = new Size(18, 18), Margin = new Padding(0, 0, 6, 0) });
        header.Controls.Add(_title);

        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0) };
        buttons.Controls.Add(_dismiss);
        buttons.Controls.Add(_settings);

        // Padding only applies to docked children, so place the content explicitly right of the accent bar.
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Margin = Padding.Empty, MinimumSize = new Size(340, 0), Location = new Point(16, 10) };
        ResizeRedraw = true;
        DoubleBuffered = true;
        layout.Controls.Add(header);
        layout.Controls.Add(_text);
        layout.Controls.Add(_since);
        layout.Controls.Add(buttons);
        Controls.Add(layout);

        _keepOnTop.Tick += (_, _) => KeepOnTop();
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.UserPreferenceChanged += OnDisplayChanged;
        SizeChanged += (_, _) => PlaceBottomRight();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public string? ShownCode { get; private set; }

    public void ShowProblem(string code, string text, DateTime? sinceUtc)
    {
        ShownCode = code;
        _text.Text = text;
        _since.Text = sinceUtc is { } s ? $"Since {Helpers.Ago(s)} — the tray icon shows a red dot until this is fixed." : "The tray icon shows a red dot until this is fixed.";
        if (!Visible) Show();
        PlaceBottomRight();
        KeepOnTop();
        _keepOnTop.Start();
    }

    public void HideProblem()
    {
        ShownCode = null;
        _keepOnTop.Stop();
        Hide();
    }

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        if (IsHandleCreated) BeginInvoke(PlaceBottomRight);
    }

    private void PlaceBottomRight()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        var margin = LogicalToDeviceUnits(12);
        Location = new Point(area.Right - Width - margin, area.Bottom - Height - margin);
    }

    /// <summary>Other always-on-top windows can cover it; re-assert topmost without stealing focus.</summary>
    private void KeepOnTop()
    {
        if (!Visible || !IsHandleCreated) return;
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var accent = new SolidBrush(_accent);
        e.Graphics.FillRectangle(accent, 0, 0, LogicalToDeviceUnits(5), Height);
        using var pen = new Pen(_border);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    private static bool IsDarkTheme()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (System.Security.SecurityException) { return false; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            SystemEvents.UserPreferenceChanged -= OnDisplayChanged;
            _keepOnTop.Dispose();
        }
        base.Dispose(disposing);
    }
}
