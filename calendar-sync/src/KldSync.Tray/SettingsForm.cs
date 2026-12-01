using System.Globalization;
using KldSync.Core;
using KldSync.Core.Ipc;

namespace KldSync.Tray;

internal sealed class SettingsForm : Form
{
    private readonly TrayContext _tray;
    private readonly TextBox _calendar = new() { Width = 220 };
    private readonly NumericUpDown _interval = new() { Minimum = AppSettings.MinInterval, Maximum = AppSettings.MaxInterval, Width = 80 };
    private readonly CheckBox _details = new() { Text = "Include meeting details (Teams link) in description", AutoSize = true };
    private readonly TextBox _claudePath = new() { Width = 360 };
    private readonly Label _statusText = new() { AutoSize = true, MaximumSize = new Size(560, 0), Font = new Font("Consolas", 9f) };

    public SettingsForm(TrayContext tray)
    {
        _tray = tray;
        Text = "KLD Calendar Sync — Settings";
        Icon = Helpers.AppIcon;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        Font = new Font("Segoe UI", 9.5f);

        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(14) };

        var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true };
        grid.Controls.Add(new Label { Text = "Google calendar name:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        grid.Controls.Add(_calendar, 1, 0);
        grid.Controls.Add(new Label { Text = "Sync interval (minutes):", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        grid.Controls.Add(_interval, 1, 1);
        grid.Controls.Add(new Label { Text = "claude.exe path:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2);
        grid.Controls.Add(_claudePath, 1, 2);
        grid.Controls.Add(_details, 1, 3);
        root.Controls.Add(Group("Sync", grid));

        var accounts = new FlowLayoutPanel { AutoSize = true, WrapContents = true, MaximumSize = new Size(580, 0) };
        accounts.Controls.Add(Action("Change Claude account", async b =>
        {
            var (ok, text) = await AccountActions.ClaudeLoginAsync(_tray, this, logoutFirst: true);
            MessageBox.Show(this, text, "Claude", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }));
        accounts.Controls.Add(Action("Change Microsoft account", async b =>
        {
            AccountActions.OpenConnectors(this, changeAccount: true);
            var (ok, text) = await AccountActions.CheckM365Async(_tray);
            MessageBox.Show(this, ok ? "Microsoft 365 signed in as: " + text : "Microsoft 365 not available: " + text,
                "Microsoft 365", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }));
        accounts.Controls.Add(Action("Check Microsoft 365", async b =>
        {
            var (ok, text) = await AccountActions.CheckM365Async(_tray);
            MessageBox.Show(this, ok ? "Microsoft 365 signed in as: " + text : "Microsoft 365 not available: " + text,
                "Microsoft 365", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }));
        accounts.Controls.Add(Action("Re-authorize Google", async b =>
        {
            var (ok, text) = await AccountActions.AuthorizeGoogleAsync(_tray);
            MessageBox.Show(this, text, "Google", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }));
        accounts.Controls.Add(Action("Run setup wizard…", b => { _tray.ShowWizard(); return Task.CompletedTask; }));
        root.Controls.Add(Group("Accounts", accounts));

        var statusPanel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        statusPanel.Controls.Add(_statusText);
        var statusButtons = new FlowLayoutPanel { AutoSize = true };
        statusButtons.Controls.Add(Action("Refresh", async b => { await _tray.SendAsync(MessageTypes.CheckClaude, quiet: true, timeout: TimeSpan.FromSeconds(90)); await _tray.SendAsync(MessageTypes.CheckGoogle, quiet: true); }));
        statusButtons.Controls.Add(Action("Sync now", async b => await _tray.SendAsync(MessageTypes.SyncNow)));
        statusButtons.Controls.Add(Action("Start service", async b =>
        {
            var err = await Helpers.EnsureServiceRunningAsync();
            if (err is not null) MessageBox.Show(this, "Could not start the service: " + err, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            await _tray.RefreshAsync();
        }));
        statusButtons.Controls.Add(Action("Open log folder", b => { Helpers.OpenFolder(AppPaths.LogDir); return Task.CompletedTask; }));
        statusPanel.Controls.Add(statusButtons);
        root.Controls.Add(Group("Status", statusPanel));

        var bottom = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Width = 580 };
        var save = new Button { Text = "Save", AutoSize = true };
        var cancel = new Button { Text = "Close", AutoSize = true };
        save.Click += async (_, _) => await SaveAsync();
        cancel.Click += (_, _) => Close();
        bottom.Controls.Add(cancel);
        bottom.Controls.Add(save);
        root.Controls.Add(bottom);
        AcceptButton = save;
        CancelButton = cancel;
        Controls.Add(root);

        LoadValues();
        _tray.StatusUpdated += Render;
        FormClosed += (_, _) => _tray.StatusUpdated -= Render;
        if (_tray.Status is { } st) Render(st); else _statusText.Text = "Service not connected.";
        Shown += async (_, _) => await _tray.RefreshAsync();
    }

    private void LoadValues()
    {
        var s = AppSettings.Load();
        _calendar.Text = s.GoogleCalendarName;
        _interval.Value = s.SyncIntervalMinutes;
        _details.Checked = s.IncludeMeetingDetails;
        _claudePath.Text = s.ClaudePath;
    }

    private async Task SaveAsync()
    {
        var s = AppSettings.Load(); // fresh copy: keep fields the service maintains
        s.GoogleCalendarName = _calendar.Text;
        s.SyncIntervalMinutes = (int)_interval.Value;
        s.IncludeMeetingDetails = _details.Checked;
        s.ClaudePath = _claudePath.Text.Trim();
        try { s.Save(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            MessageBox.Show(this, "Could not save settings: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var r = await _tray.SendAsync(MessageTypes.ReloadSettings, timeout: TimeSpan.FromSeconds(90));
        _tray.Balloon(r is { Ok: true } ? "Settings saved and applied." : "Settings saved. The service will apply them when it runs.");
        LoadValues();
    }

    private void Render(ServiceStatus s)
    {
        var inv = CultureInfo.CurrentCulture;
        string YesNo(bool? b) => b switch { true => "yes", false => "no", null => "unknown" };
        var lines = new List<string>();
        if (s.ProblemCode is not null)
            lines.Add($"⚠ PROBLEM:      {s.ProblemText ?? s.ProblemCode}");
        lines.AddRange(new[]
        {
            $"Service:        {s.State} — {s.Message}",
            $"Claude:         logged in {YesNo(s.ClaudeLoggedIn)}{(s.ClaudeAccount is null ? "" : " as " + s.ClaudeAccount)}" +
                (s.ClaudeLoginExpiresAt is { } exp ? $" (login expires {exp.ToLocalTime():yyyy-MM-dd})" : ""),
            $"M365 MCP:       reachable {YesNo(s.M365Reachable)}{(s.M365Account is null ? "" : " — " + s.M365Account)}",
            $"Google:         reachable {YesNo(s.GoogleReachable)}{(s.GoogleError is null ? "" : " — " + s.GoogleError)}",
            $"Last sync:      {Helpers.Ago(s.LastSyncUtc)} {(s.LastSyncOk switch { true => "OK", false => "FAILED", _ => "" })} {s.LastResult}",
        });
        if (s.LastCounts is { } c)
            lines.Add($"Counts:         created {c.Created}, updated {c.Updated}, deleted {c.Deleted}, unchanged {c.Unchanged} (source {c.SourceEvents})");
        lines.Add($"Next sync:      {(s.NextSyncUtc is { } n ? n.ToLocalTime().ToString("HH:mm", inv) : "—")}");
        if (s.LastTokens is { } t)
            lines.Add($"Tokens/sync:    ~{t:N0} (≈ ${s.LastCostUsd ?? 0:F3} API-equivalent, {s.LastLlmCalls ?? 1} claude call)");
        foreach (var w in s.RateWindows)
            lines.Add($"Pro {w.Name,-10} {(w.Utilization is { } u ? u.ToString("P0", inv) : "?")} used{(w.ResetsAt is { } r ? $", resets {r.ToLocalTime():MM-dd HH:mm}" : "")}");
        _statusText.Text = string.Join(Environment.NewLine, lines);
    }

    private static GroupBox Group(string title, Control content)
    {
        var g = new GroupBox { Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10), MinimumSize = new Size(600, 0) };
        content.Dock = DockStyle.Fill;
        g.Controls.Add(content);
        return g;
    }

    private Button Action(string text, Func<Button, Task> onClick)
    {
        var b = new Button { Text = text, AutoSize = true, Margin = new Padding(3) };
        b.Click += async (_, _) =>
        {
            b.Enabled = false;
            UseWaitCursor = true;
            try { await onClick(b); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { UseWaitCursor = false; b.Enabled = true; }
        };
        return b;
    }
}
