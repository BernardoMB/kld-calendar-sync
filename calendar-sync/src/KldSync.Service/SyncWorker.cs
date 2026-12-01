using KldSync.Core;
using KldSync.Core.Claude;
using KldSync.Core.Google;
using KldSync.Core.Ipc;
using KldSync.Core.State;
using KldSync.Core.Sync;

namespace KldSync.Service;

/// <summary>Scheduler + pipe server. At most one claude -p call per cycle; the schedule and Sync now are the only triggers.</summary>
public sealed class SyncWorker : BackgroundService
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(4);
    private static readonly TimeSpan NotConfiguredRecheck = TimeSpan.FromMinutes(5);

    private readonly ILogger<SyncWorker> _log;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly SemaphoreSlim _cycleLock = new(1, 1);
    private readonly ServiceStatus _status = new() { ServiceVersion = typeof(SyncWorker).Assembly.GetName().Version?.ToString(3) };

    private AppSettings _settings;
    private readonly StateStore _state;
    private readonly ClaudeCli _cli;
    private readonly ClaudeConnectorM365Source _m365;
    private readonly SyncEngine _engine;
    private PipeServer? _pipe;

    private bool _forceNext;
    private bool _syncRequested;
    private int _failureStreak;
    private DateTime _nextSyncUtc = DateTime.MinValue;
    private string? _lastAlert;

    public SyncWorker(ILogger<SyncWorker> log, IHostApplicationLifetime lifetime)
    {
        _log = log;
        _lifetime = lifetime;
        Directory.CreateDirectory(AppPaths.DataRoot);
        Directory.CreateDirectory(AppPaths.ClaudeConfigDir);
        Directory.CreateDirectory(AppPaths.ClaudeWorkDir);
        _settings = AppSettings.Load();
        _state = new StateStore(AppPaths.StateDb);
        _cli = new ClaudeCli(() => _settings, log);
        _m365 = new ClaudeConnectorM365Source(_cli, () => _settings, SaveSettings, log);
        _engine = new SyncEngine(_m365, CreateGoogleAsync, _state, () => _settings, () => DateTime.UtcNow, log);
        _status.M365Account = _state.Get("m365Account");
        _status.M365Reachable = _state.Get("m365Ok") == "1" ? true : null;
        _status.RateWindows = _engine.LastRateWindows();
        LoadLastCycle();
    }

    private void SaveSettings(AppSettings s)
    {
        lock (_gate)
        {
            // Merge only the fields the service learns, so a concurrent tray save is not overwritten.
            var current = AppSettings.Load();
            current.CalendarSearchTool = s.CalendarSearchTool;
            current.GetMeTool = s.GetMeTool;
            current.DeniedTools = s.DeniedTools;
            current.Save();
            _settings = current;
        }
    }

    private void LoadLastCycle()
    {
        var last = _state.RecentCycles(1).FirstOrDefault();
        if (last is null) return;
        _status.LastSyncUtc = last.FinishedUtc;
        _status.LastSyncOk = last.Result is nameof(OutcomeKind.Synced) or nameof(OutcomeKind.NoChanges);
        _status.LastResult = last.Message;
        _status.LastCounts = new SyncCounts { Created = last.Created, Updated = last.Updated, Deleted = last.Deleted, Unchanged = last.Unchanged, SourceEvents = last.SourceEvents };
        _status.LastTokens = last.Tokens;
        _status.LastCostUsd = last.CostUsd;
    }

    private async Task<IGoogleGateway> CreateGoogleAsync(CancellationToken ct)
    {
        var cred = await GoogleAuth.LoadAsync(ct) ?? throw new InvalidOperationException("Google is not authorized");
        return new GoogleCalendarGateway(cred, _log);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("KLD Calendar Sync service {Version} starting as {User}", _status.ServiceVersion, Environment.UserName);
        _pipe = new PipeServer(HandleAsync, _log);
        _ = Task.Run(() => _pipe.RunAsync(stoppingToken), stoppingToken);

        await RefreshReadinessAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Unexpected error in scheduler loop");
                SetState(ServiceState.Error, ex.Message);
                _nextSyncUtc = DateTime.UtcNow.AddMinutes(_settings.SyncIntervalMinutes);
            }

            var wait = _nextSyncUtc - DateTime.UtcNow;
            if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
            if (wait > TimeSpan.FromMinutes(10)) wait = TimeSpan.FromMinutes(10); // re-evaluate periodically
            try { await _wake.WaitAsync(wait, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
        _log.LogInformation("Service stopping");
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var s = _settings;
        bool requested;
        lock (_gate) { requested = _syncRequested; }

        if (s.Paused && !requested)
        {
            SetState(ServiceState.Paused, "Paused");
            _nextSyncUtc = DateTime.UtcNow.AddMinutes(10);
            return;
        }

        if (!requested && DateTime.UtcNow < _nextSyncUtc) return;

        if (!await RefreshReadinessAsync(ct))
        {
            lock (_gate) { _syncRequested = false; }
            _nextSyncUtc = DateTime.UtcNow + NotConfiguredRecheck;
            _status.NextSyncUtc = null;
            Push();
            return;
        }

        bool force;
        lock (_gate) { force = _forceNext; _forceNext = false; _syncRequested = false; }
        await RunCycleAsync(force, ct);
    }

    /// <summary>Claude logged in + M365 verified + Google token present. No LLM calls.</summary>
    private async Task<bool> RefreshReadinessAsync(CancellationToken ct)
    {
        var auth = await _cli.GetAuthStatusAsync(ct);
        if (!auth.LoggedIn)
            _log.LogWarning("Claude auth status: not logged in (method={Method}, error={Error}, claude={Path})",
                auth.AuthMethod, auth.Error, ClaudeCli.DetectClaudePath(_settings.ClaudePath) ?? "(not found)");
        _status.ClaudeLoggedIn = auth.LoggedIn;
        _status.ClaudeAccount = auth.Account;
        _status.ClaudeLoginExpiresAt = auth.LoginExpiresAt;
        var googleOk = File.Exists(AppPaths.GoogleTokenFile) && File.Exists(AppPaths.GoogleClientFile);
        if (!googleOk) _status.GoogleReachable = false;
        var m365Ok = _status.M365Reachable == true;

        var missing = new List<string>();
        if (!auth.LoggedIn) missing.Add("Claude login");
        if (!m365Ok) missing.Add("Microsoft 365 check");
        if (!googleOk) missing.Add("Google authorization");
        if (missing.Count == 0)
        {
            if (_status.ProblemCode is ProblemCodes.ClaudeLoggedOut or ProblemCodes.NotConfigured) ClearProblem();
            return true;
        }

        SetState(ServiceState.NotConfigured, "Not configured: " + string.Join(", ", missing));
        if (_settings.WizardCompleted)
        {
            if (!auth.LoggedIn)
            {
                SetProblem(ProblemCodes.ClaudeLoggedOut, "Claude is logged out" + (auth.Error is null ? "" : " (" + auth.Error + ")") +". Open Settings → Change Claude account to log in again.");
                RaiseAlert("Claude is logged out. Open Settings → Change Claude account to log in again.");
            }
            else if (!googleOk) SetProblem(ProblemCodes.GoogleAuth, "Google is not authorized. Open Settings → Re-authorize Google.");
            else if (!m365Ok) SetProblem(ProblemCodes.M365Unreachable, "The Microsoft 365 connector has not been verified. Open Settings → Check Microsoft 365.");
        }
        return false;
    }

    private async Task RunCycleAsync(bool force, CancellationToken ct)
    {
        await _cycleLock.WaitAsync(ct);
        try
        {
            SetState(ServiceState.Syncing, force ? "Syncing (manual)…" : "Syncing…");
            var o = await _engine.RunAsync(force, ct);

            _status.LastSyncUtc = DateTime.UtcNow;
            _status.LastSyncOk = o.Success;
            _status.LastResult = o.Message;
            _status.LastCounts = o.Counts;
            if (o.RateWindows.Count > 0) _status.RateWindows = o.RateWindows;
            if (o.Usage is not null)
            {
                _status.LastTokens = o.Usage.TotalTokens;
                _status.LastCostUsd = o.Usage.CostUsd;
            }
            _status.LastLlmCalls = o.LlmCalls;

            var interval = TimeSpan.FromMinutes(_settings.SyncIntervalMinutes);
            switch (o.Kind)
            {
                case OutcomeKind.Synced:
                case OutcomeKind.NoChanges:
                    _failureStreak = 0;
                    _lastAlert = null;
                    _status.M365Reachable = true;
                    _status.GoogleReachable = o.Kind == OutcomeKind.Synced || _status.GoogleReachable != false ? true : _status.GoogleReachable;
                    _state.Set("m365Ok", "1");
                    ClearProblem();
                    _nextSyncUtc = DateTime.UtcNow + interval;
                    SetState(ServiceState.Idle, o.Message);
                    break;

                case OutcomeKind.SkippedQuota:
                    _nextSyncUtc = DateTime.UtcNow + interval;
                    SetState(ServiceState.Idle, o.Message);
                    break;

                case OutcomeKind.FetchFailed when o.Failure is FetchFailure.AuthOrQuota or FetchFailure.ConnectorUnavailable:
                    _failureStreak++;
                    var backoff = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, interval.Ticks * (1L << Math.Min(_failureStreak, 10))));
                    _nextSyncUtc = DateTime.UtcNow + backoff;
                    if (o.Failure == FetchFailure.ConnectorUnavailable)
                    {
                        _status.M365Reachable = false;
                        SetProblem(ProblemCodes.M365Unreachable, "Microsoft 365 is not reachable through Claude: " + o.Message);
                        RaiseAlert("Microsoft 365 connector is not available in Claude. Open Settings → Change Microsoft account.");
                    }
                    else
                    {
                        RaiseAlert("Claude reported an auth or usage-limit problem: " + o.Message);
                        SetProblem(ProblemCodes.ClaudeAuthOrQuota, "Claude reported an auth or usage-limit problem: " + o.Message);
                    }
                    SetState(ServiceState.BackingOff, $"{o.Message} (retry in {backoff.TotalMinutes:0} min)");
                    break;

                case OutcomeKind.GoogleAuthFailed:
                    _status.GoogleReachable = false;
                    _nextSyncUtc = DateTime.UtcNow + interval;
                    RaiseAlert("Re-authorize Google: the Google token expired or was revoked. Open Settings → Re-authorize Google.");
                    SetProblem(ProblemCodes.GoogleAuth, "Google authorization expired or was revoked. Open Settings → Re-authorize Google.");
                    SetState(ServiceState.Error, o.Message);
                    break;

                default:
                    _nextSyncUtc = DateTime.UtcNow + interval;
                    if (o.Kind == OutcomeKind.GoogleFailed)
                    {
                        _status.GoogleReachable = false;
                        SetProblem(ProblemCodes.GoogleUnreachable, "Google Calendar is not reachable: " + o.Message);
                    }
                    else
                    {
                        SetProblem(ProblemCodes.SyncFailed, "The last sync failed (no changes were made): " + o.Message);
                    }
                    SetState(ServiceState.Error, o.Message);
                    break;
            }
            _status.NextSyncUtc = _settings.Paused ? null : _nextSyncUtc;
            Push();
        }
        finally { _cycleLock.Release(); }
    }

    private void SetProblem(string code, string text)
    {
        if (_status.ProblemCode != code) _status.ProblemSinceUtc = DateTime.UtcNow;
        _status.ProblemCode = code;
        _status.ProblemText = text;
        _log.LogWarning("Problem [{Code}]: {Text}", code, text);
    }

    private void ClearProblem()
    {
        if (_status.ProblemCode is null) return;
        _log.LogInformation("Problem [{Code}] resolved", _status.ProblemCode);
        _status.ProblemCode = null;
        _status.ProblemText = null;
        _status.ProblemSinceUtc = null;
    }

    private void RaiseAlert(string text)
    {
        if (text == _lastAlert) return; // once per distinct problem
        _lastAlert = text;
        _status.Alert = text;
        _status.AlertSeq++;
        _log.LogWarning("Alert: {Alert}", text);
    }

    private void SetState(ServiceState state, string message)
    {
        _status.State = state;
        _status.Message = message;
        Push();
    }

    private void Push() => _pipe?.Broadcast(_status.Clone());

    private void Wake() => _wake.Release();

    private async Task<PipeMessage> HandleAsync(PipeMessage req, CancellationToken ct)
    {
        switch (req.Type)
        {
            case MessageTypes.GetStatus:
                return new PipeMessage { Status = _status.Clone() };

            case MessageTypes.SyncNow:
                lock (_gate) { _syncRequested = true; _forceNext = true; }
                _nextSyncUtc = DateTime.MinValue;
                Wake();
                return new PipeMessage { Text = "Sync requested" };

            case MessageTypes.Pause:
                UpdateSettings(s => s.Paused = true);
                SetState(ServiceState.Paused, "Paused");
                Wake();
                return new PipeMessage { Status = _status.Clone() };

            case MessageTypes.Resume:
                UpdateSettings(s => s.Paused = false);
                _nextSyncUtc = DateTime.MinValue;
                Wake();
                return new PipeMessage { Status = _status.Clone() };

            case MessageTypes.ReloadSettings:
                lock (_gate) { _settings = AppSettings.Load(); }
                _log.LogInformation("Settings reloaded: calendar='{Cal}' interval={Int}min details={Det} paused={P}",
                    _settings.GoogleCalendarName, _settings.SyncIntervalMinutes, _settings.IncludeMeetingDetails, _settings.Paused);
                if (_status.LastSyncUtc is { } last)
                    _nextSyncUtc = last.AddMinutes(_settings.SyncIntervalMinutes);
                _status.NextSyncUtc = _settings.Paused ? null : _nextSyncUtc;
                await RefreshReadinessAsync(ct);
                if (_status.State == ServiceState.NotConfigured && await ReadyQuietAsync()) SetState(ServiceState.Idle, "Ready");
                Wake();
                return new PipeMessage { Status = _status.Clone() };

            case MessageTypes.Shutdown:
                _log.LogInformation("Shutdown requested from the tray");
                _ = Task.Run(async () => { await Task.Delay(300); _lifetime.StopApplication(); });
                return new PipeMessage { Text = "Stopping" };

            case MessageTypes.CheckClaude:
                await RefreshReadinessAsync(ct);
                return new PipeMessage { Status = _status.Clone() };

            case MessageTypes.CheckM365:
            {
                await _cycleLock.WaitAsync(ct);
                try
                {
                    var (ok, account, error, _) = await _m365.GetMeAsync(ct);
                    _status.M365Reachable = ok;
                    _status.M365Account = account;
                    _state.Set("m365Ok", ok ? "1" : "0");
                    _state.Set("m365Account", account);
                    _log.LogInformation("get_me check: ok={Ok} account={Account} error={Error}", ok, account, error);
                    if (ok && _status.ProblemCode == ProblemCodes.M365Unreachable) ClearProblem();
                    if (!ok) SetProblem(ProblemCodes.M365Unreachable, "Microsoft 365 is not reachable through Claude: " + error);
                    if (ok) await RefreshReadinessAsync(ct);
                    Push();
                    return new PipeMessage { Ok = ok, Error = error, Text = account, Status = _status.Clone() };
                }
                finally { _cycleLock.Release(); }
            }

            case MessageTypes.CheckGoogle:
                try
                {
                    var cred = await GoogleAuth.LoadAsync(ct);
                    if (cred is null) { _status.GoogleReachable = false; return new PipeMessage { Ok = false, Error = "Google is not authorized" }; }
                    var gw = new GoogleCalendarGateway(cred, _log);
                    var first = await gw.PingAsync(ct);
                    _status.GoogleReachable = true;
                    _status.GoogleError = null;
                    if (_status.ProblemCode is ProblemCodes.GoogleAuth or ProblemCodes.GoogleUnreachable) ClearProblem();
                    Push();
                    return new PipeMessage { Text = first, Status = _status.Clone() };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _status.GoogleReachable = false;
                    _status.GoogleError = GoogleAuth.IsInvalidGrant(ex) ? "invalid_grant (re-authorize Google)" : ex.Message;
                    if (GoogleAuth.IsInvalidGrant(ex)) SetProblem(ProblemCodes.GoogleAuth, "Google authorization expired or was revoked. Open Settings → Re-authorize Google.");
                    else SetProblem(ProblemCodes.GoogleUnreachable, "Google Calendar is not reachable: " + ex.Message);
                    Push();
                    return new PipeMessage { Ok = false, Error = _status.GoogleError, Status = _status.Clone() };
                }

            default:
                return new PipeMessage { Ok = false, Error = "Unknown request " + req.Type };
        }
    }

    private Task<bool> ReadyQuietAsync() =>
        Task.FromResult(_status.ClaudeLoggedIn && _status.M365Reachable == true && File.Exists(AppPaths.GoogleTokenFile));

    private void UpdateSettings(Action<AppSettings> change)
    {
        lock (_gate)
        {
            var s = AppSettings.Load();
            change(s);
            s.Save();
            _settings = s;
        }
    }
}
