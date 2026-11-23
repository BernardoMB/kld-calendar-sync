using KldSync.Core.Claude;
using KldSync.Core.Google;
using KldSync.Core.Models;
using KldSync.Core.Sync;

namespace KldSync.Tests;

public sealed class FakeM365Source : IM365Source
{
    public List<M365Event> Events { get; set; } = new();
    public bool Fail { get; set; }
    public int Calls { get; private set; }

    public Task<M365FetchResult> FetchAsync(SyncWindow window, CancellationToken ct)
    {
        Calls++;
        if (Fail) return Task.FromResult(new M365FetchResult { Success = false, Failure = FetchFailure.Incomplete, Error = "fake failure" });
        return Task.FromResult(new M365FetchResult { Success = true, Events = Events.ToList(), Calls = 1, Usage = new ClaudeUsage() });
    }
}

public sealed class FakeGoogleGateway : IGoogleGateway
{
    public sealed record Stored(string Id, NormalizedEvent? Event, Dictionary<string, string> Props, DateTime StartUtc, string Summary);

    public Dictionary<string, Stored> Events { get; } = new();
    public int Writes { get; private set; }
    public string? CreatedCalendar { get; private set; }
    private int _next;

    public Task<string> EnsureCalendarAsync(string name, CancellationToken ct)
    {
        CreatedCalendar ??= name;
        return Task.FromResult("cal-" + name);
    }

    public Task<List<GoogleEventInfo>> ListTaggedAsync(string calendarId, SyncWindow window, CancellationToken ct) =>
        Task.FromResult(Events.Values
            .Where(e => e.Props.GetValueOrDefault("kldSource") == "m365")
            .Where(e => e.StartUtc < window.EndUtc && (e.Event?.EndUtc ?? e.StartUtc) > window.StartUtc)
            .Select(e => new GoogleEventInfo(e.Id, e.Props.GetValueOrDefault("kldSource"), e.Props.GetValueOrDefault("kldKey"), e.Props.GetValueOrDefault("kldHash"), e.StartUtc))
            .ToList());

    public Task<ApplyResult> ApplyAsync(string calendarId, SyncPlan plan, CancellationToken ct)
    {
        foreach (var d in plan.Deletes) { Events.Remove(d); Writes++; }
        foreach (var (id, ev) in plan.Updates) { Events[id] = Make(id, ev); Writes++; }
        foreach (var ev in plan.Inserts) { var id = "g" + (++_next); Events[id] = Make(id, ev); Writes++; }
        return Task.FromResult(new ApplyResult(plan.Inserts.Count, plan.Updates.Count, plan.Deletes.Count, new()));
    }

    public void AddManual(string id, DateTime startUtc, string summary) =>
        Events[id] = new Stored(id, null, new Dictionary<string, string>(), startUtc, summary);

    private static Stored Make(string id, NormalizedEvent ev)
    {
        var g = GoogleEventMapper.ToGoogle(ev);
        return new Stored(id, ev, new Dictionary<string, string>(g.ExtendedProperties.Private__), ev.StartUtc, g.Summary);
    }
}

public static class Ev
{
    public static M365Event Make(string id, string subject, DateTime startUtc, int minutes = 30, string tz = "UTC",
        bool allDay = false, bool cancelled = false, string showAs = "busy", string location = "Microsoft Teams Meeting") => new()
    {
        Id = id,
        Subject = subject,
        Start = new M365DateTime { DateTime = startUtc.ToString("yyyy-MM-ddTHH:mm:ss.0000000"), TimeZone = tz },
        End = new M365DateTime { DateTime = startUtc.AddMinutes(minutes).ToString("yyyy-MM-ddTHH:mm:ss.0000000"), TimeZone = tz },
        IsAllDay = allDay,
        IsCancelled = cancelled,
        ShowAs = showAs,
        Location = location,
        Summary = "Join: https://teams.microsoft.com/l/meetup-join/secret Passcode: 1234",
    };
}
