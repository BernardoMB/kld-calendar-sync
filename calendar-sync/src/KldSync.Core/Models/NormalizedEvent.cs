namespace KldSync.Core.Models;

/// <summary>Event after normalization: trimmed, times as UTC instants, original zone kept, content hash computed.</summary>
public sealed record NormalizedEvent
{
    public required string Key { get; init; }
    public required string Subject { get; init; }
    public required DateTime StartUtc { get; init; }
    public required DateTime EndUtc { get; init; }
    /// <summary>Wall-clock start/end in the source zone (used for all-day dates).</summary>
    public required DateTime StartLocal { get; init; }
    public required DateTime EndLocal { get; init; }
    /// <summary>IANA zone id (or "UTC").</summary>
    public required string TimeZone { get; init; }
    public required bool IsAllDay { get; init; }
    public required bool IsCancelled { get; init; }
    public required string ShowAs { get; init; }
    public required string Location { get; init; }
    /// <summary>Meeting details; empty unless IncludeMeetingDetails is on.</summary>
    public required string Details { get; init; }
    public required string Hash { get; init; }

    public bool IsFree => string.Equals(ShowAs, "free", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the sync engine needs to know about an event already in Google.</summary>
public sealed record GoogleEventInfo(string GoogleId, string? Source, string? Key, string? Hash, DateTime? StartUtc);
