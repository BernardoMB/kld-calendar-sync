using KldSync.Core.Models;

namespace KldSync.Core.Sync;

public sealed record SyncPlan(
    IReadOnlyList<NormalizedEvent> Inserts,
    IReadOnlyList<(string GoogleId, NormalizedEvent Event)> Updates,
    IReadOnlyList<string> Deletes,
    int Unchanged)
{
    public int Writes => Inserts.Count + Updates.Count + Deletes.Count;
}

/// <summary>Deterministic diff between the desired (M365) list and what is in Google. No I/O.</summary>
public static class SyncPlanner
{
    public const string SourceTag = "m365";

    public static SyncPlan Plan(IReadOnlyList<NormalizedEvent> desired, IEnumerable<GoogleEventInfo> google, SyncWindow window)
    {
        // Only ever consider events the app created (kldSource=m365). Anything else in the calendar is invisible here.
        var ours = google
            .Where(g => g.Source == SourceTag && !string.IsNullOrEmpty(g.Key))
            .OrderBy(g => g.GoogleId, StringComparer.Ordinal)
            .GroupBy(g => g.Key!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var desiredByKey = desired.ToDictionary(e => e.Key, StringComparer.Ordinal);
        var inserts = new List<NormalizedEvent>();
        var updates = new List<(string, NormalizedEvent)>();
        var deletes = new List<string>();
        var unchanged = 0;

        foreach (var ev in desired)
        {
            if (!ours.TryGetValue(ev.Key, out var copies))
            {
                inserts.Add(ev);
                continue;
            }
            // Keep one copy (prefer one already up to date), delete the rest.
            var keep = copies.FirstOrDefault(c => c.Hash == ev.Hash) ?? copies[0];
            deletes.AddRange(copies.Where(c => !ReferenceEquals(c, keep)).Select(c => c.GoogleId));
            if (keep.Hash == ev.Hash) unchanged++;
            else updates.Add((keep.GoogleId, ev));
        }

        // Keys gone from the source: delete only when the Google copy starts inside the window.
        foreach (var (key, copies) in ours)
        {
            if (desiredByKey.ContainsKey(key)) continue;
            deletes.AddRange(copies.Where(c => c.StartUtc is { } s && window.Contains(s)).Select(c => c.GoogleId));
        }

        deletes.Sort(StringComparer.Ordinal);
        return new SyncPlan(inserts, updates, deletes, unchanged);
    }
}
