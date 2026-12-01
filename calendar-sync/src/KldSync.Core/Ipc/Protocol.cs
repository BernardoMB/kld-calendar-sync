using System.Text.Json;
using System.Text.Json.Serialization;
using KldSync.Core.Claude;

namespace KldSync.Core.Ipc;

/// <summary>Pipe protocol: newline-delimited JSON. Requests carry an id; the response echoes it. StatusChanged is pushed.</summary>
public static class MessageTypes
{
    public const string GetStatus = "GetStatus";
    public const string SyncNow = "SyncNow";
    public const string Pause = "Pause";
    public const string Resume = "Resume";
    public const string ReloadSettings = "ReloadSettings";
    public const string Shutdown = "Shutdown";
    public const string CheckClaude = "CheckClaude";   // claude auth status (no LLM)
    public const string CheckM365 = "CheckM365";       // one get_me call (the only LLM call outside a sync)
    public const string CheckGoogle = "CheckGoogle";   // Google API ping (no LLM)
    public const string StatusChanged = "StatusChanged";
    public const string Response = "Response";
}

public sealed class PipeMessage
{
    public string Type { get; set; } = "";
    public string? Id { get; set; }
    public bool Ok { get; set; } = true;
    public string? Error { get; set; }
    public string? Text { get; set; }
    public ServiceStatus? Status { get; set; }

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Serialize() => JsonSerializer.Serialize(this, Json);
    public static PipeMessage? Parse(string line)
    {
        try { return JsonSerializer.Deserialize<PipeMessage>(line, Json); }
        catch (JsonException) { return null; }
    }
}

public static class ProblemCodes
{
    public const string ClaudeLoggedOut = "claude-logged-out";
    public const string ClaudeAuthOrQuota = "claude-auth-or-quota";
    public const string M365Unreachable = "m365-unreachable";
    public const string GoogleAuth = "google-auth";
    public const string GoogleUnreachable = "google-unreachable";
    public const string SyncFailed = "sync-failed";
    public const string NotConfigured = "not-configured";
    /// <summary>Set by the tray (not the service) when the service can't be reached.</summary>
    public const string ServiceDown = "service-down";
}

public enum ServiceState { Starting, NotConfigured, Idle, Syncing, Paused, BackingOff, Error }

public sealed class SyncCounts
{
    public int Created { get; set; }
    public int Updated { get; set; }
    public int Deleted { get; set; }
    public int Unchanged { get; set; }
    public int SourceEvents { get; set; }
    public override string ToString() => $"+{Created} ~{Updated} -{Deleted} ={Unchanged} (source {SourceEvents})";
}

public sealed class ServiceStatus
{
    public ServiceState State { get; set; } = ServiceState.Starting;
    public string Message { get; set; } = "";
    public DateTime? LastSyncUtc { get; set; }
    public bool? LastSyncOk { get; set; }
    public string? LastResult { get; set; }
    public SyncCounts? LastCounts { get; set; }
    public DateTime? NextSyncUtc { get; set; }

    public bool ClaudeLoggedIn { get; set; }
    public string? ClaudeAccount { get; set; }
    public DateTimeOffset? ClaudeLoginExpiresAt { get; set; }
    public bool? M365Reachable { get; set; }
    public string? M365Account { get; set; }
    public bool? GoogleReachable { get; set; }
    public string? GoogleError { get; set; }

    public List<RateWindow> RateWindows { get; set; } = new();
    public long? LastTokens { get; set; }
    public double? LastCostUsd { get; set; }
    public int? LastLlmCalls { get; set; }

    /// <summary>
    /// Current problem that needs the user's attention, or null when healthy. Stable code per kind of problem
    /// (see <see cref="ProblemCodes"/>) so the tray can show one persistent alert and remember a dismissal.
    /// </summary>
    public string? ProblemCode { get; set; }
    public string? ProblemText { get; set; }
    public DateTime? ProblemSinceUtc { get; set; }

    /// <summary>One-shot notification the tray shows as a balloon (the service sets it once per distinct problem).</summary>
    public string? Alert { get; set; }
    public long AlertSeq { get; set; }
    public string? ServiceVersion { get; set; }

    public ServiceStatus Clone() => JsonSerializer.Deserialize<ServiceStatus>(JsonSerializer.Serialize(this, PipeMessage.Json), PipeMessage.Json)!;
}
