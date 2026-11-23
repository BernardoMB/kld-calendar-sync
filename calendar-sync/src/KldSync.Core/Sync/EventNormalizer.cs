using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using KldSync.Core.Models;

namespace KldSync.Core.Sync;

public sealed record SyncWindow(DateTime StartUtc, DateTime EndUtc)
{
    public static SyncWindow FromNow(DateTime nowUtc, int days)
    {
        var start = new DateTime(nowUtc.Ticks - nowUtc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        return new SyncWindow(start, start.AddDays(days));
    }

    /// <summary>An event belongs to the window when it STARTS inside [start, end). Events that began earlier are never touched.</summary>
    public bool Contains(DateTime startUtc) => startUtc >= StartUtc && startUtc < EndUtc;
}

public static class EventNormalizer
{
    /// <summary>Version tag mixed into every hash; bump when the Google mapping changes so all events get re-patched.</summary>
    public const string MappingVersion = "v1";

    public static NormalizedEvent? Normalize(M365Event e, bool includeDetails)
    {
        var key = e.Id?.Trim();
        if (string.IsNullOrEmpty(key) || e.Start?.DateTime is null || e.End?.DateTime is null) return null;

        var startZone = ResolveZone(e.Start.TimeZone);
        var endZone = ResolveZone(e.End.TimeZone);
        if (!TryParseWallClock(e.Start.DateTime, out var startLocal, out var startIsUtc) ||
            !TryParseWallClock(e.End.DateTime, out var endLocal, out var endIsUtc)) return null;

        var startUtc = startIsUtc ? DateTime.SpecifyKind(startLocal, DateTimeKind.Utc) : ToUtc(startLocal, startZone);
        var endUtc = endIsUtc ? DateTime.SpecifyKind(endLocal, DateTimeKind.Utc) : ToUtc(endLocal, endZone);
        if (endUtc < startUtc) endUtc = startUtc;

        var ev = new NormalizedEvent
        {
            Key = key,
            Subject = Clean(e.Subject),
            StartUtc = startUtc,
            EndUtc = endUtc,
            StartLocal = startLocal,
            EndLocal = endLocal,
            TimeZone = IanaId(startZone),
            IsAllDay = e.IsAllDay,
            IsCancelled = e.IsCancelled,
            ShowAs = Clean(e.ShowAs).ToLowerInvariant(),
            Location = Clean(e.Location),
            Details = includeDetails ? Clean(e.Summary) : "",
            Hash = "",
        };
        return ev with { Hash = ComputeHash(ev) };
    }

    /// <summary>Normalize, drop invalid/out-of-window events, sort by (startUtc, key), dedup, then drop cancelled ones.</summary>
    public static List<NormalizedEvent> Prepare(IEnumerable<M365Event> raw, SyncWindow window, bool includeDetails)
    {
        var list = raw.Select(r => Normalize(r, includeDetails))
            .Where(e => e is not null && window.Contains(e.StartUtc))
            .Select(e => e!)
            .ToList();
        return SortAndDedup(list).Where(e => !e.IsCancelled).ToList();
    }

    public static List<NormalizedEvent> SortAndDedup(IEnumerable<NormalizedEvent> events)
    {
        var sorted = events
            .OrderBy(e => e.StartUtc)
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .ThenBy(e => e.IsCancelled)
            .ThenBy(e => e.Hash, StringComparer.Ordinal)
            .ToList();

        // 1) Same key: keep one. lastModified is not available from search, so keep the first in sort order
        //    (deterministic); a non-cancelled copy sorts before a cancelled one with the same start.
        var byKey = new Dictionary<string, NormalizedEvent>(StringComparer.Ordinal);
        foreach (var e in sorted)
        {
            if (!byKey.TryGetValue(e.Key, out var existing) || (existing.IsCancelled && !e.IsCancelled))
                byKey[e.Key] = e;
        }
        var unique = sorted.Where(e => ReferenceEquals(byKey[e.Key], e)).ToList();

        // 2) Cross-key duplicates (same subject + start + end): keep the first in sort order.
        var seen = new HashSet<(string, DateTime, DateTime)>();
        var result = new List<NormalizedEvent>(unique.Count);
        foreach (var e in unique)
        {
            if (e.IsCancelled) { result.Add(e); continue; }
            if (seen.Add((e.Subject.ToUpperInvariant(), e.StartUtc, e.EndUtc))) result.Add(e);
        }
        return result;
    }

    public static string ComputeHash(NormalizedEvent e)
    {
        var canonical = string.Join("\u001f",
            MappingVersion,
            e.Subject,
            e.StartUtc.ToString("O", CultureInfo.InvariantCulture),
            e.EndUtc.ToString("O", CultureInfo.InvariantCulture),
            e.TimeZone,
            e.IsAllDay ? "1" : "0",
            e.ShowAs,
            e.Location,
            e.IsCancelled ? "1" : "0",
            e.Details);
        return Sha256(canonical);
    }

    /// <summary>Hash over the whole sorted list plus the settings that affect the Google side.</summary>
    public static string ListHash(IEnumerable<NormalizedEvent> sorted, string calendarName)
    {
        var sb = new StringBuilder();
        sb.Append(MappingVersion).Append('|').Append(calendarName).Append('\n');
        foreach (var e in sorted) sb.Append(e.Key).Append(':').Append(e.Hash).Append('\n');
        return Sha256(sb.ToString());
    }

    public static string Sha256(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    private static string Clean(string? s) => (s ?? "").Trim();

    /// <summary>Parses "2026-11-23T14:30:00.0000000" (wall clock). If the string carries Z or an offset, returns UTC.</summary>
    internal static bool TryParseWallClock(string s, out DateTime value, out bool isUtc)
    {
        s = s.Trim();
        isUtc = false;
        var t = s.IndexOf('T');
        var timePart = t >= 0 ? s[(t + 1)..] : "";
        if (s.EndsWith('Z') || timePart.Contains('+') || timePart.Contains('-'))
        {
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            {
                value = DateTime.SpecifyKind(dto.UtcDateTime, DateTimeKind.Unspecified);
                isUtc = true;
                return true;
            }
            value = default;
            return false;
        }
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            value = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
            return true;
        }
        value = default;
        return false;
    }

    internal static TimeZoneInfo ResolveZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Trim().Equals("UTC", StringComparison.OrdinalIgnoreCase) ||
            id.Trim().Equals("tzone://Microsoft/Utc", StringComparison.OrdinalIgnoreCase))
            return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }

    private static DateTime ToUtc(DateTime wallClock, TimeZoneInfo zone)
    {
        if (zone == TimeZoneInfo.Utc) return DateTime.SpecifyKind(wallClock, DateTimeKind.Utc);
        // Invalid local times (DST gap) shift forward by an hour, like Outlook does.
        if (zone.IsInvalidTime(wallClock)) wallClock = wallClock.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(wallClock, zone);
    }

    internal static string IanaId(TimeZoneInfo zone)
    {
        if (zone == TimeZoneInfo.Utc || zone.Id is "UTC" or "Etc/UTC") return "UTC";
        if (zone.HasIanaId) return zone.Id;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : "UTC";
    }
}
