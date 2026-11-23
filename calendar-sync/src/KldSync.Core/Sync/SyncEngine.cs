using System.Text.Json;
using KldSync.Core.Claude;
using KldSync.Core.Google;
using KldSync.Core.Ipc;
using KldSync.Core.Models;
using KldSync.Core.State;
using Microsoft.Extensions.Logging;

namespace KldSync.Core.Sync;

public enum OutcomeKind { Synced, NoChanges, SkippedQuota, FetchFailed, GoogleAuthFailed, GoogleFailed }

public sealed class SyncOutcome
{
    public OutcomeKind Kind { get; init; }
    public bool Success => Kind is OutcomeKind.Synced or OutcomeKind.NoChanges;
    public string Message { get; init; } = "";
    public FetchFailure Failure { get; init; }
    public SyncCounts Counts { get; init; } = new();
    public ClaudeUsage? Usage { get; init; }
    public List<RateWindow> RateWindows { get; init; } = new();
    public int LlmCalls { get; init; }
}

/// <summary>One sync cycle: fetch (one claude call) → normalize/sort/dedup → hash check → diff → apply. Deterministic.</summary>
public sealed class SyncEngine
{
    public const string FiveHourWindow = "five_hour";

    private readonly IM365Source _m365;
    private readonly Func<CancellationToken, Task<IGoogleGateway>> _google;
    private readonly StateStore _state;
    private readonly Func<AppSettings> _settings;
    private readonly Func<DateTime> _clock;
    private readonly ILogger _log;

    public SyncEngine(IM365Source m365, Func<CancellationToken, Task<IGoogleGateway>> google, StateStore state,
        Func<AppSettings> settings, Func<DateTime> clock, ILogger log)
    {
        _m365 = m365;
        _google = google;
        _state = state;
        _settings = settings;
        _clock = clock;
        _log = log;
    }

    public List<RateWindow> LastRateWindows()
    {
        var json = _state.Get("rateWindows");
        if (json is null) return new();
        try { return JsonSerializer.Deserialize<List<RateWindow>>(json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>Skip when the previous run reported five-hour utilization above the threshold and the window has not reset.</summary>
    public string? QuotaBlock(DateTime nowUtc)
    {
        var max = _settings().MaxFiveHourUtilization;
        var w = LastRateWindows().FirstOrDefault(x => x.Name.Contains("five", StringComparison.OrdinalIgnoreCase) || x.Name.Contains("5h", StringComparison.OrdinalIgnoreCase));
        if (w?.Utilization is not { } u || u <= max) return null;
        if (w.ResetsAt is { } reset && reset.UtcDateTime <= nowUtc) return null;
        return $"Claude five-hour utilization {u:P0} > {max:P0}; skipping until {w.ResetsAt?.ToLocalTime():t}";
    }

    public async Task<SyncOutcome> RunAsync(bool force, CancellationToken ct)
    {
        var started = _clock();
        var s = _settings();
        var outcome = await RunCoreAsync(force, s, started, ct);
        _state.AddCycle(new CycleRecord(started, _clock(), outcome.Kind.ToString(), outcome.Counts.Created, outcome.Counts.Updated,
            outcome.Counts.Deleted, outcome.Counts.Unchanged, outcome.Counts.SourceEvents, outcome.Message, _state.Get("lastListHash"),
            outcome.Usage?.TotalTokens ?? 0, outcome.Usage?.CostUsd ?? 0));
        return outcome;
    }

    private async Task<SyncOutcome> RunCoreAsync(bool force, AppSettings s, DateTime now, CancellationToken ct)
    {
        if (QuotaBlock(now) is { } q)
        {
            _log.LogWarning("{Msg}", q);
            return new SyncOutcome { Kind = OutcomeKind.SkippedQuota, Message = q, RateWindows = LastRateWindows() };
        }

        var window = SyncWindow.FromNow(now, s.WindowDays);
        var fetch = await _m365.FetchAsync(window, ct);
        if (fetch.RateWindows.Count > 0) _state.Set("rateWindows", JsonSerializer.Serialize(fetch.RateWindows));
        if (fetch.Usage is { } usage)
            _log.LogInformation("claude usage: turns={Turns} input={In} output={Out} cacheCreate={CC} cacheRead={CR} cost=${Cost:F4} duration={Ms}ms",
                usage.NumTurns, usage.InputTokens, usage.OutputTokens, usage.CacheCreationTokens, usage.CacheReadTokens, usage.CostUsd, usage.DurationMs);
        foreach (var w in fetch.RateWindows)
            _log.LogInformation("claude rate window {Name}: utilization={Util} resets={Reset} status={Status}", w.Name, w.Utilization, w.ResetsAt, w.Status);

        if (!fetch.Success)
        {
            _log.LogError("M365 fetch failed ({Failure}): {Error}. No Google changes this cycle.", fetch.Failure, fetch.Error);
            return new SyncOutcome
            {
                Kind = OutcomeKind.FetchFailed, Failure = fetch.Failure, Message = fetch.Error ?? "fetch failed",
                Usage = fetch.Usage, RateWindows = fetch.RateWindows, LlmCalls = 1,
            };
        }

        var desired = EventNormalizer.Prepare(fetch.Events, window, s.IncludeMeetingDetails);
        var listHash = EventNormalizer.ListHash(desired, s.GoogleCalendarName);
        var counts = new SyncCounts { SourceEvents = desired.Count };

        if (!force && listHash == _state.Get("lastListHash"))
        {
            _log.LogInformation("No changes ({Count} events, list hash unchanged); zero Google writes", desired.Count);
            counts.Unchanged = desired.Count;
            return new SyncOutcome { Kind = OutcomeKind.NoChanges, Message = "No changes", Counts = counts, Usage = fetch.Usage, RateWindows = fetch.RateWindows, LlmCalls = 1 };
        }

        try
        {
            var google = await _google(ct);
            var calId = await google.EnsureCalendarAsync(s.GoogleCalendarName, ct);
            var existing = await google.ListTaggedAsync(calId, window, ct);
            var plan = SyncPlanner.Plan(desired, existing, window);
            _log.LogInformation("Plan: insert={I} update={U} delete={D} unchanged={N} (source={S}, google tagged={G})",
                plan.Inserts.Count, plan.Updates.Count, plan.Deletes.Count, plan.Unchanged, desired.Count, existing.Count);

            var applied = plan.Writes == 0 ? new ApplyResult(0, 0, 0, new()) : await google.ApplyAsync(calId, plan, ct);
            counts.Created = applied.Created;
            counts.Updated = applied.Updated;
            counts.Deleted = applied.Deleted;
            counts.Unchanged = plan.Unchanged;

            var after = plan.Writes == 0 ? existing : await google.ListTaggedAsync(calId, window, ct);
            var byKey = desired.ToDictionary(e => e.Key, StringComparer.Ordinal);
            _state.ReplaceMappings(after.Where(g => g.Key is not null && byKey.ContainsKey(g.Key))
                .Select(g => (g.Key!, g.GoogleId, g.Hash ?? "")), now);

            if (applied.Errors.Count > 0)
            {
                foreach (var e in applied.Errors.Take(20)) _log.LogError("Google write failed: {Err}", e);
                // Do not record the list hash: the next cycle re-plans and repairs.
                return new SyncOutcome { Kind = OutcomeKind.GoogleFailed, Message = $"{applied.Errors.Count} Google writes failed", Counts = counts, Usage = fetch.Usage, RateWindows = fetch.RateWindows, LlmCalls = 1 };
            }

            _state.Set("lastListHash", listHash);
            var msg = plan.Writes == 0 ? "No changes" : $"Synced: {counts}";
            _log.LogInformation("{Msg}", msg);
            return new SyncOutcome { Kind = plan.Writes == 0 ? OutcomeKind.NoChanges : OutcomeKind.Synced, Message = msg, Counts = counts, Usage = fetch.Usage, RateWindows = fetch.RateWindows, LlmCalls = 1 };
        }
        catch (Exception ex) when (GoogleAuth.IsInvalidGrant(ex))
        {
            _log.LogError("Google authorization expired or revoked (invalid_grant)");
            return new SyncOutcome { Kind = OutcomeKind.GoogleAuthFailed, Message = "Google authorization expired. Re-authorize Google in Settings.", Counts = counts, Usage = fetch.Usage, RateWindows = fetch.RateWindows, LlmCalls = 1 };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "Google sync failed");
            return new SyncOutcome { Kind = OutcomeKind.GoogleFailed, Message = "Google error: " + ex.Message, Counts = counts, Usage = fetch.Usage, RateWindows = fetch.RateWindows, LlmCalls = 1 };
        }
    }
}
