using KldSync.Core;
using KldSync.Core.Ipc;

namespace KldSync.Tray;

/// <summary>First-run wizard: 1) Claude login 2) Microsoft 365 check 3) Google authorization 4) test sync.</summary>
internal sealed class WizardForm : Form
{
    private readonly TrayContext _tray;
    private readonly Label _claudeState = StateLabel(), _m365State = StateLabel(), _googleState = StateLabel(), _syncState = StateLabel();
    private readonly Button _claudeBtn = Btn("Log in to Claude"), _m365Btn = Btn("Check Microsoft 365"), _m365Open = Btn("Open connectors page"),
        _googleBtn = Btn("Authorize Google"), _syncBtn = Btn("Run test sync"), _finish = Btn("Finish");
    private bool _claudeOk, _m365Ok, _googleOk;
    private bool _waitingSync;
    private bool _sawSyncing;

    public WizardForm(TrayContext tray)
    {
        _tray = tray;
        Text = "KLD Calendar Sync — first-run setup";
        Icon = Helpers.AppIcon;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        Font = new Font("Segoe UI", 9.5f);

        var t = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Padding = new Padding(16), Dock = DockStyle.Fill };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 300));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.Controls.Add(new Label { Text = "Set up these three things. The service does not sync until all three are green.", AutoSize = true, MaximumSize = new Size(640, 0), Margin = new Padding(3, 3, 3, 12) }, 0, 0);
        t.SetColumnSpan(t.GetControlFromPosition(0, 0)!, 3);

        AddStep(t, 1, "1. Claude (your Pro subscription)", _claudeState, _claudeBtn, null);
        AddStep(t, 2, "2. Microsoft 365 (claude.ai connector)", _m365State, _m365Btn, _m365Open);
        AddStep(t, 3, "3. Google Calendar", _googleState, _googleBtn, null);
        AddStep(t, 4, "4. Test sync", _syncState, _syncBtn, null);
        t.Controls.Add(_finish, 2, 5);
        Controls.Add(t);

        _claudeBtn.Click += async (_, _) => await Run(_claudeBtn, async () =>
        {
            var (ok, text) = await AccountActions.ClaudeLoginAsync(_tray, this, logoutFirst: false);
            SetClaude(ok, text);
        });
        _m365Btn.Click += async (_, _) => await Run(_m365Btn, async () =>
        {
            _m365State.Text = "Checking (one get_me call through Claude)…";
            var (ok, text) = await AccountActions.CheckM365Async(_tray);
            SetM365(ok, ok ? text : text + " — click \"Open connectors page\", connect Microsoft 365, then check again.");
            if (ok) _m365Btn.Text = "Check again";
        });
        _m365Open.Click += (_, _) => { AccountActions.OpenConnectors(this, changeAccount: false); _m365Btn.Text = "Check again"; };
        _googleBtn.Click += async (_, _) => await Run(_googleBtn, async () =>
        {
            _googleState.Text = "Waiting for consent in the browser…";
            var (ok, text) = await AccountActions.AuthorizeGoogleAsync(_tray);
            SetGoogle(ok, text);
        });
        _syncBtn.Click += async (_, _) =>
        {
            _waitingSync = true;
            _sawSyncing = false;
            _syncBtn.Enabled = false;
            _syncState.Text = "Syncing… (one Claude call, then Google writes)";
            _syncState.ForeColor = SystemColors.ControlText;
            var r = await _tray.SendAsync(MessageTypes.SyncNow, quiet: true);
            if (r is null) { _waitingSync = false; _syncBtn.Enabled = true; _syncState.Text = "Service not reachable"; }
        };
        _finish.Click += (_, _) =>
        {
            var s = AppSettings.Load();
            s.WizardCompleted = true;
            s.Save();
            _ = _tray.SendAsync(MessageTypes.ReloadSettings, quiet: true);
            Close();
        };

        _tray.StatusUpdated += OnStatus;
        FormClosed += (_, _) => _tray.StatusUpdated -= OnStatus;
        Shown += async (_, _) => await InitialChecksAsync();
        UpdateButtons();
    }

    private async Task InitialChecksAsync()
    {
        var claude = Helpers.EnsureClaudePathInSettings();
        if (claude is not null)
        {
            var st = await Helpers.ClaudeStatusAsync(claude);
            SetClaude(st.LoggedIn, st.LoggedIn ? $"Logged in{(st.Account is null ? "" : " as " + st.Account)}" : "Not logged in");
        }
        else SetClaude(false, "claude.exe not found — install the Claude Code CLI first");
        var s = _tray.Status;
        if (s?.M365Reachable == true) SetM365(true, s.M365Account ?? "OK");
        else _m365State.Text = "Not checked yet";
        SetGoogle(File.Exists(AppPaths.GoogleTokenFile), File.Exists(AppPaths.GoogleTokenFile) ? "Authorized" : "Not authorized");
        _syncState.Text = "Available when steps 1–3 are green";
    }

    private void OnStatus(ServiceStatus s)
    {
        if (!_waitingSync) return;
        if (s.State == ServiceState.Syncing) { _sawSyncing = true; return; }
        if (!_sawSyncing) return;
        _waitingSync = false;
        _syncBtn.Enabled = true;
        var c = s.LastCounts;
        var ok = s.LastSyncOk == true;
        _syncState.ForeColor = ok ? Color.ForestGreen : Color.Firebrick;
        _syncState.Text = ok && c is not null
            ? $"✔ {c.SourceEvents} events: created {c.Created}, updated {c.Updated}, deleted {c.Deleted}, unchanged {c.Unchanged}"
            : "✖ " + (s.LastResult ?? s.Message);
        UpdateButtons();
    }

    private void SetClaude(bool ok, string text) { _claudeOk = ok; Show(_claudeState, ok, text); UpdateButtons(); }
    private void SetM365(bool ok, string text) { _m365Ok = ok; Show(_m365State, ok, text); UpdateButtons(); }
    private void SetGoogle(bool ok, string text) { _googleOk = ok; Show(_googleState, ok, text); UpdateButtons(); }

    private static void Show(Label l, bool ok, string text)
    {
        l.Text = (ok ? "✔ " : "✖ ") + text;
        l.ForeColor = ok ? Color.ForestGreen : Color.Firebrick;
    }

    private void UpdateButtons()
    {
        _m365Btn.Enabled = _claudeOk;
        _m365Open.Enabled = true;
        _syncBtn.Enabled = _claudeOk && _m365Ok && _googleOk && !_waitingSync;
        _finish.Enabled = _claudeOk && _m365Ok && _googleOk;
    }

    private async Task Run(Button b, Func<Task> action)
    {
        b.Enabled = false;
        UseWaitCursor = true;
        try { await action(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { UseWaitCursor = false; b.Enabled = true; UpdateButtons(); }
    }

    private static void AddStep(TableLayoutPanel t, int row, string title, Label state, Button b1, Button? b2)
    {
        var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(3, 6, 3, 6) };
        p.Controls.Add(new Label { Text = title, AutoSize = true, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) });
        p.Controls.Add(state);
        t.Controls.Add(p, 0, row);
        t.Controls.Add(b1, 1, row);
        if (b2 is not null) t.Controls.Add(b2, 2, row);
    }

    private static Label StateLabel() => new() { AutoSize = true, MaximumSize = new Size(300, 0), Text = "…" };
    private static Button Btn(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(6, 10, 3, 3) };
}
