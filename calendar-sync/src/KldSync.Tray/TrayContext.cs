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
        _poll.Tick += async (_, _) => await RefreshAsync();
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
        var tip = $"KLD Calendar Sync — {s.State}\nLast sync: {last}{counts}";
        _icon.Text = tip.Length > 127 ? tip[..127] : tip;
        _statusItem.Text = $"{s.State}: {Trim(s.Message, 60)}";
        _pause.Text = s.State == ServiceState.Paused ? "Resume" : "Pause";
        _syncNow.Enabled = s.State != ServiceState.Syncing;

        if (_lastAlertSeq < 0) _lastAlertSeq = s.AlertSeq - (s.Alert is null ? 0 : 1);
        if (s.AlertSeq > _lastAlertSeq && s.Alert is not null)
        {
            _lastAlertSeq = s.AlertSeq;
            _icon.ShowBalloonTip(10000, "KLD Calendar Sync", s.Alert, ToolTipIcon.Warning);
        }
        StatusUpdated?.Invoke(s);
    }

    private void ApplyDisconnected()
    {
        _icon.Text = "KLD Calendar Sync — service not running";
        _statusItem.Text = "Service not running";
        _pause.Text = "Resume";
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
