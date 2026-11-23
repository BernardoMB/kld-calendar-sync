using KldSync.Core;
using KldSync.Core.Google;
using KldSync.Core.Models;
using KldSync.Core.State;
using KldSync.Core.Sync;
using Microsoft.Extensions.Logging.Abstractions;

namespace KldSync.Tests;

public class PlannerTests
{
    private static readonly DateTime Now = new(2026, 11, 22, 18, 0, 0, DateTimeKind.Utc);
    private static readonly SyncWindow W = SyncWindow.FromNow(Now, 30);

    private static NormalizedEvent N(string key, string subject = "S", double hours = 1) =>
        EventNormalizer.Normalize(Ev.Make(key, subject, Now.AddHours(hours)), false)!;

    private static GoogleEventInfo G(string id, NormalizedEvent e, string? hash = null) =>
        new(id, "m365", e.Key, hash ?? e.Hash, e.StartUtc);

    [Fact]
    public void Inserts_New()
    {
        var p = SyncPlanner.Plan(new[] { N("a") }, Array.Empty<GoogleEventInfo>(), W);
        Assert.Single(p.Inserts);
        Assert.Equal(1, p.Writes);
    }

    [Fact]
    public void NoOp_WhenHashMatches()
    {
        var a = N("a");
        var p = SyncPlanner.Plan(new[] { a }, new[] { G("g1", a) }, W);
        Assert.Equal(0, p.Writes);
        Assert.Equal(1, p.Unchanged);
    }

    [Fact]
    public void Updates_WhenHashDiffers()
    {
        var a = N("a");
        var p = SyncPlanner.Plan(new[] { a }, new[] { G("g1", a, "old") }, W);
        Assert.Single(p.Updates);
        Assert.Equal("g1", p.Updates[0].GoogleId);
    }

    [Fact]
    public void Deletes_WhenMissingFromSource_InsideWindowOnly()
    {
        var gone = N("gone");
        var outside = new GoogleEventInfo("g2", "m365", "old", "h", Now.AddDays(-1));
        var p = SyncPlanner.Plan(Array.Empty<NormalizedEvent>(), new[] { G("g1", gone), outside }, W);
        Assert.Equal(new[] { "g1" }, p.Deletes);
    }

    [Fact]
    public void NeverTouches_UntaggedEvents()
    {
        var manual = new GoogleEventInfo("mine", null, null, null, Now.AddHours(1));
        var otherSource = new GoogleEventInfo("other", "something", "a", "h", Now.AddHours(1));
        var p = SyncPlanner.Plan(new[] { N("a") }, new[] { manual, otherSource }, W);
        Assert.Empty(p.Deletes);
        Assert.Empty(p.Updates);
        Assert.Single(p.Inserts);
    }

    [Fact]
    public void Duplicates_SameKey_KeepOneDeleteRest()
    {
        var a = N("a");
        var p = SyncPlanner.Plan(new[] { a }, new[] { G("g2", a, "stale"), G("g1", a), G("g3", a) }, W);
        Assert.Equal(new[] { "g2", "g3" }, p.Deletes);
        Assert.Empty(p.Updates);
        Assert.Equal(1, p.Unchanged);
    }
}

public class EngineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kldtest-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 11, 22, 18, 0, 0, DateTimeKind.Utc);
    private readonly AppSettings _settings = new();
    private readonly FakeM365Source _m365 = new();
    private readonly FakeGoogleGateway _google = new();
    private readonly StateStore _state;
    private readonly SyncEngine _engine;

    public EngineTests()
    {
        Directory.CreateDirectory(_dir);
        _state = new StateStore(Path.Combine(_dir, "state.db"));
        _engine = new SyncEngine(_m365, _ => Task.FromResult<IGoogleGateway>(_google), _state, () => _settings, () => _now, NullLogger.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task FullSync_IsIdempotent()
    {
        _m365.Events = Enumerable.Range(0, 41).Select(i => Ev.Make("id" + i, "Meeting " + (i % 7), _now.AddHours(1 + i * 7))).ToList();
        _m365.Events.Add(Ev.Make("id0", "Meeting 0", _now.AddHours(1))); // duplicate key from paging overlap
        var first = await _engine.RunAsync(force: false, default);
        Assert.Equal(OutcomeKind.Synced, first.Kind);
        Assert.Equal(41, first.Counts.Created);
        Assert.Equal(41, _google.Events.Count);

        var writes = _google.Writes;
        var second = await _engine.RunAsync(force: false, default);
        Assert.Equal(OutcomeKind.NoChanges, second.Kind);
        Assert.Equal(writes, _google.Writes);

        var forced = await _engine.RunAsync(force: true, default);
        Assert.Equal(OutcomeKind.NoChanges, forced.Kind);
        Assert.Equal(writes, _google.Writes);
        Assert.Equal(41, forced.Counts.Unchanged);
    }

    [Fact]
    public async Task Changes_UpdateAndDelete_LeaveManualEventsAlone()
    {
        _m365.Events = new() { Ev.Make("a", "A", _now.AddHours(1)), Ev.Make("b", "B", _now.AddHours(2)) };
        await _engine.RunAsync(false, default);
        _google.AddManual("manual", _now.AddHours(3), "My own event");

        _m365.Events = new() { Ev.Make("a", "A renamed", _now.AddHours(1)) };
        var r = await _engine.RunAsync(false, default);
        Assert.Equal(1, r.Counts.Updated);
        Assert.Equal(1, r.Counts.Deleted);
        Assert.Contains("manual", _google.Events.Keys);
        Assert.Equal(2, _google.Events.Count);
    }

    [Fact]
    public async Task FailedFetch_MakesNoGoogleChanges()
    {
        _m365.Events = new() { Ev.Make("a", "A", _now.AddHours(1)) };
        await _engine.RunAsync(false, default);
        var writes = _google.Writes;
        _m365.Fail = true;
        var r = await _engine.RunAsync(false, default);
        Assert.Equal(OutcomeKind.FetchFailed, r.Kind);
        Assert.Equal(writes, _google.Writes);
        Assert.Single(_google.Events);
    }

    [Fact]
    public async Task DeletedStateDb_RebuildsFromGoogleTags()
    {
        _m365.Events = new() { Ev.Make("a", "A", _now.AddHours(1)), Ev.Make("b", "B", _now.AddHours(2)) };
        await _engine.RunAsync(false, default);
        var writes = _google.Writes;

        var fresh = new SyncEngine(_m365, _ => Task.FromResult<IGoogleGateway>(_google), new StateStore(Path.Combine(_dir, "fresh.db")), () => _settings, () => _now, NullLogger.Instance);
        var r = await fresh.RunAsync(false, default);
        Assert.Equal(OutcomeKind.NoChanges, r.Kind);
        Assert.Equal(writes, _google.Writes);
        Assert.Equal(2, _google.Events.Count);
    }

    [Fact]
    public async Task QuotaAboveThreshold_SkipsCycle()
    {
        _state.Set("rateWindows", System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new KldSync.Core.Claude.RateWindow { Name = "five_hour", Utilization = 0.9, ResetsAt = new DateTimeOffset(_now.AddHours(1)) },
        }));
        var r = await _engine.RunAsync(false, default);
        Assert.Equal(OutcomeKind.SkippedQuota, r.Kind);
        Assert.Equal(0, _m365.Calls);

        _now = _now.AddHours(2); // window reset
        Assert.Null(_engine.QuotaBlock(_now));
    }
}

public class SettingsTests
{
    [Fact]
    public void RoundTrip_AndClamp()
    {
        var path = Path.Combine(Path.GetTempPath(), "kld-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var s = new AppSettings { GoogleCalendarName = "  Work ", SyncIntervalMinutes = 2, IncludeMeetingDetails = true, DeniedTools = new() { "b", "a", "a" } };
            s.Save(path);
            var r = AppSettings.Load(path);
            Assert.Equal("Work", r.GoogleCalendarName);
            Assert.Equal(AppSettings.MinInterval, r.SyncIntervalMinutes);
            Assert.True(r.IncludeMeetingDetails);
            Assert.Equal(new[] { "a", "b" }, r.DeniedTools);

            r.SyncIntervalMinutes = 99999;
            r.Save(path);
            Assert.Equal(AppSettings.MaxInterval, AppSettings.Load(path).SyncIntervalMinutes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Defaults_WhenMissingOrCorrupt()
    {
        var path = Path.Combine(Path.GetTempPath(), "kld-settings-" + Guid.NewGuid().ToString("N") + ".json");
        Assert.Equal("KLD", AppSettings.Load(path).GoogleCalendarName);
        File.WriteAllText(path, "{ not json");
        try { Assert.Equal(30, AppSettings.Load(path).SyncIntervalMinutes); }
        finally { File.Delete(path); }
    }
}
