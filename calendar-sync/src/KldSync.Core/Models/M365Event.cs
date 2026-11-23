using System.Text.Json.Serialization;

namespace KldSync.Core.Models;

/// <summary>Raw event as returned by the connector's outlook_calendar_search tool (only the fields we use).</summary>
public sealed class M365Event
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("subject")] public string? Subject { get; set; }
    [JsonPropertyName("start")] public M365DateTime? Start { get; set; }
    [JsonPropertyName("end")] public M365DateTime? End { get; set; }
    [JsonPropertyName("isAllDay")] public bool IsAllDay { get; set; }
    [JsonPropertyName("isCancelled")] public bool IsCancelled { get; set; }
    [JsonPropertyName("showAs")] public string? ShowAs { get; set; }
    [JsonPropertyName("location")] public string? Location { get; set; }
    [JsonPropertyName("summary")] public string? Summary { get; set; }
}

public sealed class M365DateTime
{
    [JsonPropertyName("dateTime")] public string? DateTime { get; set; }
    [JsonPropertyName("timeZone")] public string? TimeZone { get; set; }
}

/// <summary>Footer object that closes each page of outlook_calendar_search.</summary>
public sealed class PageFooter
{
    public bool MoreResults { get; init; }
    public int? NextOffset { get; init; }
    public int? TotalResultCount { get; init; }
}
