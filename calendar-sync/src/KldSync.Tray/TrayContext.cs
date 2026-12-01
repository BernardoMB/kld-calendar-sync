using KldSync.Core;
using KldSync.Core.Ipc;

namespace KldSync.Tray;

internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _syncNow, _pause, _statusItem;
    private readonly System.Windows.Forms.Timer _poll;
    private readonly SynchronizationContext _ui;
    public PipeClient Pipe { get; } = new();
    public ServiceStatus? Status { get; private set; }
    public event Action<ServiceStatus>? StatusUpdated;

    private long _lastAlertSeq = -1;
    private static readonly TimeSpan ServiceDownGrace = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReminderAfter = TimeSpan.FromHours(4);
    private readonly AlertWindow _alert = new();
    private string? _dismissedCode;
    private DateTime _dismissedAtUtc;
    private DateTime? _disconnectedSince;
    private SettingsForm? _settings;
    private WizardForm? _wizard;
    private bool _exiting;

    public TrayContext(bool showWizard)
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _statusItem = new ToolStripMenuItem("Starting…") { Enabled = false };
        _syncNow = new ToolStripMenuItem("Sync now", null, async (_, _) => await SendAsync(MessageTypes.SyncNow));
        _pause = new ToolStripMenuItem("Pause", null, async (_, _) => await TogglePauseAsync());
        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[]
        {
            _statusItem,
            new ToolStripSeparator(),
            _syncNow,
            new ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings()),
            new ToolStripMenuItem("Open log folder", null, (_, _) => Helpers.OpenFolder(AppPaths.LogDir)),
            _pause,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, async (_, _) => await ExitAsync()),
        });

        _icon = new NotifyIcon
        {
            Icon = Helpers.AppIcon,
            Text = "KLD Calendar Sync",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ShowSettings();
        _icon.BalloonTipClicked += (_, _) => ShowSettings();

        Pipe.StatusChanged += s => _ui.Post(_ => Apply(s), null);
        Pipe.Disconnected += () => _ui.Post(_ => { if (!_exiting) ApplyDisconnected(); }, null);

        _poll = new System.Windows.Forms.Timer { Interval = 30_000 };
        _poll.Tick += async (_, _) => await PollAsync();
        _alert.SettingsClicked += ShowSettings;
        _alert.DismissClicked += DismissAlert;
        _poll.Start();

        _ = StartupAsync(showWizard);
    }

    private async Task StartupAsync(bool forceWizard)
    {
        Helpers.EnsureClaudePathInSettings();
        // On logon: make sure the service is running (it stops itself on Exit), then Resume.
        var err = await Helpers.EnsureServiceRunningAsync();
        if (err is not null) _icon.ShowBalloonTip(5000, "KLD Calendar Sync", "Could not start the sync service: " + err, ToolTipIcon.Warning);
        for (var i = 0; i < 15 && !await Pipe.EnsureConnectedAsync(); i++) await Task.Delay(1000);
        await SendAsync(MessageTypes.Resume, quiet: true);
        await RefreshAsync();

        var settings = AppSettings.Load();
        if (forceWizard || !settings.WizardCompleted) ShowWizard();
    }

    /// <summary>Every 30 s: refresh status; if the service is unreachable, try to start it (Exit closes the tray too, so it's never wanted stopped).</summary>
    private async Task PollAsync()
    {
        if (_exiting) return;
        await RefreshAsync();
        if (Status is not null && Pipe.IsConnected) return;
        if (Helpers.ServiceStatus() is System.ServiceProcess.ServiceControllerStatus.Stopped)
        {
            var err = await Helpers.EnsureServiceRunningAsync();
            if (err is null) await RefreshAsync();
        }
    }

    public async Task RefreshAsync()
    {
        try
        {
            var r = await Pipe.SendAsync(MessageTypes.GetStatus, TimeSpan.FromSeconds(10));
            if (r.Status is not null) Apply(r.Status);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            ApplyDisconnected();
        }
    }

    public async Task<PipeMessage?> SendAsync(string type, bool quiet = false, TimeSpan? timeout = null)
    {
        try
        {
            var r = await Pipe.SendAsync(type, timeout);
            if (r.Status is not null) Apply(r.Status);
            if (!r.Ok && !quiet) _icon.ShowBalloonTip(5000, "KLD Calendar Sync", r.Error ?? "Request failed", ToolTipIcon.Warning);
            return r;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            if (!quiet) _icon.ShowBalloonTip(5000, "KLD Calendar Sync", ex.Message, ToolTipIcon.Warning);
            return null;
        }
    }

    private async Task TogglePauseAsync()
    {
        var paused = Status?.State == ServiceState.Paused || AppSettings.Load().Paused;
        await SendAsync(paused ? MessageTypes.Resume : MessageTypes.Pause);
    }

    private void Apply(ServiceStatus s)
    {
        Status = s;
        var last = s.LastSyncUtc is null ? "never" : $"{Helpers.Ago(s.LastSyncUtc)} {(s.LastSyncOk == true ? "OK" : "failed")}";
        var counts = s.LastCounts is { } c ? $" +{c.Created} ~{c.Updated} -{c.Deleted} ={c.Unchanged}" : "";
        var problem = s.ProblemCode is null ? "" : "\n⚠ " + (s.ProblemText ?? s.ProblemCode);
        var tip = $"KLD Calendar Sync — {s.State}\nLast sync: {last}{counts}{problem}";
        _icon.Text = tip.Length > 127 ? tip[..126] + "…" : tip;
        _statusItem.Text = $"{s.State}: {Trim(s.Message, 60)}";
        _pause.Text = s.State == ServiceState.Paused ? "Resume" : "Pause";
        _syncNow.Enabled = s.State != ServiceState.Syncing;

        // The persistent alert window replaces the one-shot balloons for problems.
        _lastAlertSeq = s.AlertSeq;
        _disconnectedSince = null;
        EvaluateProblem(s.ProblemCode, s.ProblemText, s.ProblemSinceUtc);
        StatusUpdated?.Invoke(s);
    }

    private void ApplyDisconnected()
    {
        _icon.Text = "KLD Calendar Sync — service not running";
        _statusItem.Text = "Service not running";
        _pause.Text = "Resume";
        if (_exiting) return;
        _disconnectedSince ??= DateTime.UtcNow;
        // Grace period: the service is briefly unreachable during restarts and upgrades.
        if (DateTime.UtcNow - _disconnectedSince.Value >= ServiceDownGrace)
            EvaluateProblem(ProblemCodes.ServiceDown,
                "The sync service is not running, so your calendar is not being synced. The tray tries to restart it every 30 seconds.",
                _disconnectedSince);
    }

    /// <summary>
    /// One persistent alert per problem. Dismiss hides it until the problem changes, is fixed and comes back,
    /// or <see cref="ReminderAfter"/> passes while it is still unresolved. The tray icon keeps a red dot meanwhile.
    /// </summary>
    private void EvaluateProblem(string? code, string? text, DateTime? sinceUtc)
    {
        if (code is null)
        {
            _dismissedCode = null;
            _icon.Icon = Helpers.AppIcon;
            _alert.HideProblem();
            return;
        }
        _icon.Icon = ProblemIcon;
        if (AlertPolicy.Decide(code, _dismissedCode, _dismissedAtUtc, DateTime.UtcNow, ReminderAfter) == AlertAction.Hide)
        {
            _alert.HideProblem();
            return;
        }
        _alert.ShowProblem(code, text ?? code, sinceUtc);
    }

    private void DismissAlert()
    {
        _dismissedCode = _alert.ShownCode;
        _dismissedAtUtc = DateTime.UtcNow;
        _alert.HideProblem();
    }

    private static Icon? _problemIcon;
    /// <summary>The app icon with a red dot: visible in the notification area while a problem is unresolved.</summary>
    private static Icon ProblemIcon
    {
        get
        {
            if (_problemIcon is not null) return _problemIcon;
            var size = SystemInformation.SmallIconSize.Width;
            using var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.DrawIcon(new Icon(Helpers.AppIcon, size, size), new Rectangle(0, 0, size, size));
                var d = size * 9 / 16;
                using var white = new SolidBrush(Color.White);
                using var red = new SolidBrush(Color.FromArgb(209, 52, 56));
                g.FillEllipse(white, size - d - 1, size - d - 1, d + 1, d + 1);
                g.FillEllipse(red, size - d, size - d, d - 1, d - 1);
            }
            _problemIcon = Icon.FromHandle(bmp.GetHicon());
            return _problemIcon;
        }
    }

    private static string Trim(string s, int n) => s.Length > n ? s[..n] + "…" : s;

    public void ShowSettings()
    {
        if (_settings is { IsDisposed: false }) { _settings.Activate(); return; }
        _settings = new SettingsForm(this);
        _settings.Show();
    }

    public void ShowWizard()
    {
        if (_wizard is { IsDisposed: false }) { _wizard.Activate(); return; }
        _wizard = new WizardForm(this);
        _wizard.Show();
    }

    private async Task ExitAsync()
    {
        _exiting = true;
        await SendAsync(MessageTypes.Shutdown, quiet: true, timeout: TimeSpan.FromSeconds(5));
        _poll.Stop();
        _alert.HideProblem();
        _icon.Visible = false;
        Pipe.Dispose();
        ExitThread();
    }

    public void Balloon(string text, ToolTipIcon icon = ToolTipIcon.Info) => _icon.ShowBalloonTip(5000, "KLD Calendar Sync", text, icon);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _icon.Dispose();
            _poll.Dispose();
        }
        base.Dispose(disposing);
    }
}
