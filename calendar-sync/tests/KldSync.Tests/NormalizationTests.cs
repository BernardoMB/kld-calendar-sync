using KldSync.Core.Models;
using KldSync.Core.Sync;

namespace KldSync.Tests;

public class NormalizationTests
{
    private static readonly DateTime Now = new(2026, 11, 22, 18, 0, 0, DateTimeKind.Utc);
    private static readonly SyncWindow Window = SyncWindow.FromNow(Now, 30);

    [Fact]
    public void Normalize_TrimsAndParsesUtc()
    {
        var e = Ev.Make(" id1 ", "  Platform Daily  ", Now.AddHours(2));
        e.Location = "  Room 1 ";
        var n = EventNormalizer.Normalize(e, includeDetails: false)!;
        Assert.Equal("id1", n.Key);
        Assert.Equal("Platform Daily", n.Subject);
        Assert.Equal("Room 1", n.Location);
        Assert.Equal(Now.AddHours(2), n.StartUtc);
        Assert.Equal(DateTimeKind.Utc, n.StartUtc.Kind);
        Assert.Equal("UTC", n.TimeZone);
        Assert.Equal("", n.Details);
    }

    [Fact]
    public void Normalize_ConvertsWindowsZoneToUtcAndIana()
    {
        var e = new M365Event
        {
            Id = "x", Subject = "S",
            Start = new M365DateTime { DateTime = "2026-12-01T09:00:00.0000000", TimeZone = "Pacific Standard Time" },
            End = new M365DateTime { DateTime = "2026-12-01T10:00:00.0000000", TimeZone = "Pacific Standard Time" },
        };
        var n = EventNormalizer.Normalize(e, false)!;
        Assert.Equal(new DateTime(2026, 12, 1, 17, 0, 0, DateTimeKind.Utc), n.StartUtc);
        Assert.Equal("America/Los_Angeles", n.TimeZone);
    }

    [Fact]
    public void Normalize_IncludesDetailsOnlyWhenEnabled()
    {
        var e = Ev.Make("a", "S", Now.AddHours(1));
        Assert.Equal("", EventNormalizer.Normalize(e, false)!.Details);
        Assert.Contains("teams.microsoft.com", EventNormalizer.Normalize(e, true)!.Details);
        Assert.NotEqual(EventNormalizer.Normalize(e, false)!.Hash, EventNormalizer.Normalize(e, true)!.Hash);
    }

    [Fact]
    public void Normalize_RejectsMissingIdOrTimes()
    {
        Assert.Null(EventNormalizer.Normalize(new M365Event { Subject = "x" }, false));
        Assert.Null(EventNormalizer.Normalize(new M365Event { Id = "a", Start = new() { DateTime = "garbage" }, End = new() { DateTime = "garbage" } }, false));
    }

    [Fact]
    public void Hash_IsStableAndSensitiveToContent()
    {
        var a = EventNormalizer.Normalize(Ev.Make("a", "S", Now.AddHours(1)), false)!;
        var b = EventNormalizer.Normalize(Ev.Make("a", "S", Now.AddHours(1)), false)!;
        Assert.Equal(a.Hash, b.Hash);
        Assert.Equal(64, a.Hash.Length);
        Assert.NotEqual(a.Hash, EventNormalizer.Normalize(Ev.Make("a", "S2", Now.AddHours(1)), false)!.Hash);
        Assert.NotEqual(a.Hash, EventNormalizer.Normalize(Ev.Make("a", "S", Now.AddHours(1), showAs: "free"), false)!.Hash);
        Assert.NotEqual(a.Hash, EventNormalizer.Normalize(Ev.Make("a", "S", Now.AddHours(1), minutes: 45), false)!.Hash);
        // Summary text is not part of the hash when details are off.
        var c = Ev.Make("a", "S", Now.AddHours(1));
        c.Summary = "different body";
        Assert.Equal(a.Hash, EventNormalizer.Normalize(c, false)!.Hash);
    }

    [Fact]
    public void ListHash_IndependentOfInputOrder()
    {
        var raw = new[] { Ev.Make("b", "B", Now.AddHours(3)), Ev.Make("a", "A", Now.AddHours(1)), Ev.Make("c", "C", Now.AddHours(2)) };
        var h1 = EventNormalizer.ListHash(EventNormalizer.Prepare(raw, Window, false), "KLD");
        var h2 = EventNormalizer.ListHash(EventNormalizer.Prepare(raw.Reverse(), Window, false), "KLD");
        Assert.Equal(h1, h2);
        Assert.NotEqual(h1, EventNormalizer.ListHash(EventNormalizer.Prepare(raw, Window, false), "Other"));
    }

    [Fact]
    public void Prepare_SortsByStartThenKey()
    {
        var t = Now.AddHours(5);
        var raw = new[] { Ev.Make("z", "Z", t), Ev.Make("a", "A", t), Ev.Make("m", "M", Now.AddHours(1)) };
        var list = EventNormalizer.Prepare(raw, Window, false);
        Assert.Equal(new[] { "m", "a", "z" }, list.Select(e => e.Key));
    }

    [Fact]
    public void Prepare_CollapsesSameKey()
    {
        var raw = new[] { Ev.Make("a", "A", Now.AddHours(1)), Ev.Make("a", "A", Now.AddHours(1)), Ev.Make("b", "B", Now.AddHours(2)) };
        Assert.Equal(2, EventNormalizer.Prepare(raw, Window, false).Count);
    }

    [Fact]
    public void Prepare_CollapsesCrossKeyDuplicates_KeepsFirstInSortOrder()
    {
        var t = Now.AddHours(1);
        var raw = new[] { Ev.Make("k2", "Standup", t), Ev.Make("k1", "standup", t), Ev.Make("k3", "Standup", t, minutes: 60) };
        var list = EventNormalizer.Prepare(raw, Window, false);
        Assert.Equal(new[] { "k1", "k3" }, list.Select(e => e.Key));
    }

    [Fact]
    public void Prepare_KeepsRecurrenceInstancesSeparate()
    {
        // Recurring meetings arrive already expanded: same subject, different ids and days.
        var raw = Enumerable.Range(0, 5).Select(i => Ev.Make("occ" + i, "Platform Daily", Now.Date.AddDays(i + 1).AddHours(14.5))).ToList();
        var list = EventNormalizer.Prepare(raw, Window, false);
        Assert.Equal(5, list.Count);
        Assert.Equal(5, list.Select(e => e.Key).Distinct().Count());
    }

    [Fact]
    public void Prepare_DropsCancelled()
    {
        var raw = new[] { Ev.Make("a", "A", Now.AddHours(1), cancelled: true), Ev.Make("b", "B", Now.AddHours(2)) };
        Assert.Equal(new[] { "b" }, EventNormalizer.Prepare(raw, Window, false).Select(e => e.Key));
    }

    [Fact]
    public void Window_Boundaries()
    {
        var raw = new[]
        {
            Ev.Make("before", "x", Now.AddSeconds(-1)),
            Ev.Make("atStart", "x", Window.StartUtc),
            Ev.Make("last", "x", Window.EndUtc.AddSeconds(-1)),
            Ev.Make("atEnd", "x", Window.EndUtc),
            Ev.Make("after", "x", Window.EndUtc.AddDays(1)),
        };
        var keys = EventNormalizer.Prepare(raw, Window, false).Select(e => e.Key).ToList();
        Assert.Equal(new[] { "atStart", "last" }, keys);
    }

    [Fact]
    public void AllDay_MapsToDates()
    {
        var e = new M365Event
        {
            Id = "ad", Subject = "Holiday", IsAllDay = true,
            Start = new M365DateTime { DateTime = "2026-12-25T00:00:00.0000000", TimeZone = "UTC" },
            End = new M365DateTime { DateTime = "2026-12-26T00:00:00.0000000", TimeZone = "UTC" },
        };
        var g = KldSync.Core.Google.GoogleEventMapper.ToGoogle(EventNormalizer.Normalize(e, false)!);
        Assert.Equal("2026-12-25", g.Start.Date);
        Assert.Equal("2026-12-26", g.End.Date);
        Assert.Null(g.Start.DateTimeDateTimeOffset);
    }

    [Fact]
    public void Mapper_NeverCopiesAttendeesOrDetailsByDefault_AndSetsTransparency()
    {
        var n = EventNormalizer.Normalize(Ev.Make("a", "S", Now.AddHours(1), showAs: "free"), false)!;
        var g = KldSync.Core.Google.GoogleEventMapper.ToGoogle(n);
        Assert.Null(g.Attendees);
        Assert.DoesNotContain("teams.microsoft.com", g.Description);
        Assert.Equal("transparent", g.Transparency);
        Assert.Equal("m365", g.ExtendedProperties.Private__["kldSource"]);
        Assert.Equal("a", g.ExtendedProperties.Private__["kldKey"]);
        Assert.Equal(n.Hash, g.ExtendedProperties.Private__["kldHash"]);
        var busy = KldSync.Core.Google.GoogleEventMapper.ToGoogle(EventNormalizer.Normalize(Ev.Make("b", "S", Now.AddHours(1)), false)!);
        Assert.Equal("opaque", busy.Transparency);
    }
}
