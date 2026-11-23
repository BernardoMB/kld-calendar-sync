using System.Globalization;
using System.Net;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Calendar.v3;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Requests;
using Google.Apis.Services;
using KldSync.Core.Models;
using KldSync.Core.Sync;
using Microsoft.Extensions.Logging;

namespace KldSync.Core.Google;

public sealed record ApplyResult(int Created, int Updated, int Deleted, List<string> Errors);

public interface IGoogleGateway
{
    Task<string> EnsureCalendarAsync(string name, CancellationToken ct);
    Task<List<GoogleEventInfo>> ListTaggedAsync(string calendarId, SyncWindow window, CancellationToken ct);
    Task<ApplyResult> ApplyAsync(string calendarId, SyncPlan plan, CancellationToken ct);
}

public static class GoogleEventMapper
{
    public const string Banner = "Synced from Microsoft 365 by KLD Calendar Sync. Changes made here are overwritten on the next sync.";

    public static Event ToGoogle(NormalizedEvent e)
    {
        var ge = new Event
        {
            Summary = e.Subject.Length > 0 ? e.Subject : "(no subject)",
            Location = e.Location.Length > 0 ? e.Location : null,
            Description = e.Details.Length > 0 ? Banner + "\n\n" + e.Details : Banner,
            Transparency = e.IsFree ? "transparent" : "opaque",
            ExtendedProperties = new Event.ExtendedPropertiesData
            {
                Private__ = new Dictionary<string, string>
                {
                    ["kldSource"] = SyncPlanner.SourceTag,
                    ["kldKey"] = e.Key,
                    ["kldHash"] = e.Hash,
                },
            },
            // Attendees are never copied, so Google never sends invitations.
        };
        if (e.IsAllDay)
        {
            var startDate = e.StartLocal.Date;
            var endDate = e.EndLocal.Date <= startDate ? startDate.AddDays(1) : e.EndLocal.Date;
            ge.Start = new EventDateTime { Date = startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            ge.End = new EventDateTime { Date = endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        }
        else
        {
            ge.Start = new EventDateTime { DateTimeDateTimeOffset = new DateTimeOffset(e.StartUtc, TimeSpan.Zero), TimeZone = e.TimeZone };
            ge.End = new EventDateTime { DateTimeDateTimeOffset = new DateTimeOffset(e.EndUtc, TimeSpan.Zero), TimeZone = e.TimeZone };
        }
        return ge;
    }

    private static string? Val(IDictionary<string, string>? d, string k) => d is not null && d.TryGetValue(k, out var v) ? v : null;

    public static GoogleEventInfo FromGoogle(Event ge)
    {
        IDictionary<string, string>? p = ge.ExtendedProperties?.Private__;
        DateTime? start = null;
        if (ge.Start?.DateTimeDateTimeOffset is { } dto) start = dto.UtcDateTime;
        else if (ge.Start?.Date is { } d && DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dd))
            start = DateTime.SpecifyKind(dd, DateTimeKind.Utc);
        return new GoogleEventInfo(ge.Id, Val(p, "kldSource"), Val(p, "kldKey"), Val(p, "kldHash"), start);
    }
}

public sealed class GoogleCalendarGateway : IGoogleGateway
{
    private readonly CalendarService _svc;
    private readonly ILogger _log;

    public GoogleCalendarGateway(UserCredential credential, ILogger log)
    {
        _svc = new CalendarService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "KLD Calendar Sync",
        });
        _log = log;
    }

    public async Task<string> PingAsync(CancellationToken ct)
    {
        var req = _svc.CalendarList.List();
        req.MaxResults = 1;
        var r = await req.ExecuteAsync(ct);
        return r.Items?.FirstOrDefault()?.Summary ?? "(no calendars)";
    }

    public async Task<string> EnsureCalendarAsync(string name, CancellationToken ct)
    {
        string? pageToken = null;
        do
        {
            var req = _svc.CalendarList.List();
            req.PageToken = pageToken;
            req.MinAccessRole = CalendarListResource.ListRequest.MinAccessRoleEnum.Owner;
            var page = await WithRetry(() => req.ExecuteAsync(ct), ct);
            var hit = page.Items?.Where(c => c.Summary == name).OrderBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault();
            if (hit is not null) return hit.Id;
            pageToken = page.NextPageToken;
        } while (pageToken is not null);

        var tz = TimeZoneInfo.Local.HasIanaId ? TimeZoneInfo.Local.Id
            : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : "UTC";
        var created = await WithRetry(() => _svc.Calendars.Insert(new global::Google.Apis.Calendar.v3.Data.Calendar { Summary = name, TimeZone = tz }).ExecuteAsync(ct), ct);
        _log.LogInformation("Created Google calendar '{Name}'", name);
        return created.Id;
    }

    public async Task<List<GoogleEventInfo>> ListTaggedAsync(string calendarId, SyncWindow window, CancellationToken ct)
    {
        var list = new List<GoogleEventInfo>();
        string? pageToken = null;
        do
        {
            var req = _svc.Events.List(calendarId);
            req.PrivateExtendedProperty = new[] { "kldSource=" + SyncPlanner.SourceTag };
            req.TimeMinDateTimeOffset = new DateTimeOffset(window.StartUtc, TimeSpan.Zero);
            req.TimeMaxDateTimeOffset = new DateTimeOffset(window.EndUtc, TimeSpan.Zero);
            req.SingleEvents = true;
            req.ShowDeleted = false;
            req.MaxResults = 2500;
            req.PageToken = pageToken;
            var page = await WithRetry(() => req.ExecuteAsync(ct), ct);
            if (page.Items is not null) list.AddRange(page.Items.Where(i => i.Status != "cancelled").Select(GoogleEventMapper.FromGoogle));
            pageToken = page.NextPageToken;
        } while (pageToken is not null);
        return list;
    }

    private sealed record Op(string Kind, string? GoogleId, NormalizedEvent? Event);

    public async Task<ApplyResult> ApplyAsync(string calendarId, SyncPlan plan, CancellationToken ct)
    {
        var ops = new List<Op>();
        ops.AddRange(plan.Deletes.Select(id => new Op("delete", id, null)));
        ops.AddRange(plan.Updates.Select(u => new Op("update", u.GoogleId, u.Event)));
        ops.AddRange(plan.Inserts.Select(e => new Op("insert", null, e)));

        int created = 0, updated = 0, deleted = 0;
        var errors = new List<string>();
        var pending = ops;
        var delay = TimeSpan.FromSeconds(2);
        for (var attempt = 0; attempt < 5 && pending.Count > 0; attempt++)
        {
            if (attempt > 0)
            {
                _log.LogWarning("Google throttled {Count} requests; retrying in {Delay}", pending.Count, delay);
                await Task.Delay(delay, ct);
                delay *= 2;
            }
            var retry = new List<Op>();
            foreach (var chunk in pending.Chunk(50))
            {
                var batch = new BatchRequest(_svc);
                foreach (var op in chunk)
                {
                    IClientServiceRequest req = op.Kind switch
                    {
                        "delete" => _svc.Events.Delete(calendarId, op.GoogleId),
                        "update" => _svc.Events.Update(GoogleEventMapper.ToGoogle(op.Event!), calendarId, op.GoogleId),
                        _ => _svc.Events.Insert(GoogleEventMapper.ToGoogle(op.Event!), calendarId),
                    };
                    var captured = op;
                    batch.Queue<object>(req, (_, error, _, msg) =>
                    {
                        if (error is null)
                        {
                            switch (captured.Kind) { case "delete": deleted++; break; case "update": updated++; break; default: created++; break; }
                            return;
                        }
                        var code = (int)msg.StatusCode;
                        if (captured.Kind == "delete" && code is 404 or 410) { deleted++; return; }
                        if (code == 429 || code >= 500 || (code == 403 && error.Errors?.Any(e => e.Reason is "rateLimitExceeded" or "userRateLimitExceeded") == true))
                        {
                            retry.Add(captured);
                            return;
                        }
                        errors.Add($"{captured.Kind} {captured.GoogleId ?? captured.Event?.Subject}: {code} {error.Message}");
                    });
                }
                await batch.ExecuteAsync(ct);
            }
            pending = retry;
        }
        errors.AddRange(pending.Select(p => $"{p.Kind} {p.GoogleId ?? p.Event?.Subject}: still throttled after retries"));
        return new ApplyResult(created, updated, deleted, errors);
    }

    private async Task<T> WithRetry<T>(Func<Task<T>> call, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        for (var attempt = 0; ; attempt++)
        {
            try { return await call(); }
            catch (GoogleApiException ex) when (attempt < 4 && (ex.HttpStatusCode == (HttpStatusCode)429 || (int)ex.HttpStatusCode >= 500 ||
                                                   (ex.HttpStatusCode == HttpStatusCode.Forbidden && ex.Error?.Errors?.Any(e => e.Reason is "rateLimitExceeded" or "userRateLimitExceeded") == true)))
            {
                _log.LogWarning("Google returned {Code}; retrying in {Delay}", (int)ex.HttpStatusCode, delay);
                await Task.Delay(delay, ct);
                delay *= 2;
            }
        }
    }
}
