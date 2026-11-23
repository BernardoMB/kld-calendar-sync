using System.Text.Json;
using System.Text.Json.Serialization;

namespace KldSync.Core;

public sealed class AppSettings
{
    public const int MinInterval = 5;
    public const int MaxInterval = 1440;

    public string GoogleCalendarName { get; set; } = "KLD";
    public int SyncIntervalMinutes { get; set; } = 30;
    public bool IncludeMeetingDetails { get; set; }
    public bool Paused { get; set; }
    public int WindowDays { get; set; } = 30;

    /// <summary>Full path to claude.exe. Empty = auto-detect.</summary>
    public string ClaudePath { get; set; } = "";
    public string ClaudeModel { get; set; } = "haiku";
    public string ClaudeEffort { get; set; } = "low";
    public int ClaudeMaxTurns { get; set; } = 10;
    public int ClaudeTimeoutSeconds { get; set; } = 300;
    public int PageSize { get; set; } = 12;
    public int FallbackPageSize { get; set; } = 8;
    public double MaxFiveHourUtilization { get; set; } = 0.85;

    /// <summary>Fully qualified tool names discovered from the CLI's init event.</summary>
    public string CalendarSearchTool { get; set; } = "mcp__claude_ai_Microsoft_365__outlook_calendar_search";
    public string GetMeTool { get; set; } = "mcp__claude_ai_Microsoft_365__get_me";

    /// <summary>Cached deny list (every connector tool except the one in use). Refreshed when init shows unknown tools.</summary>
    public List<string> DeniedTools { get; set; } = new();

    /// <summary>Set by the tray when the first-run wizard has finished.</summary>
    public bool WizardCompleted { get; set; }

    public void Normalize()
    {
        GoogleCalendarName = string.IsNullOrWhiteSpace(GoogleCalendarName) ? "KLD" : GoogleCalendarName.Trim();
        SyncIntervalMinutes = Math.Clamp(SyncIntervalMinutes, MinInterval, MaxInterval);
        WindowDays = Math.Clamp(WindowDays, 1, 90);
        PageSize = Math.Clamp(PageSize, 1, 25);
        FallbackPageSize = Math.Clamp(FallbackPageSize, 1, PageSize);
        ClaudeMaxTurns = Math.Clamp(ClaudeMaxTurns, 2, 50);
        ClaudeTimeoutSeconds = Math.Clamp(ClaudeTimeoutSeconds, 30, 3600);
        DeniedTools = DeniedTools.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static AppSettings Load(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        AppSettings s;
        try
        {
            s = File.Exists(path)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions) ?? new AppSettings()
                : new AppSettings();
        }
        catch (JsonException)
        {
            s = new AppSettings();
        }
        s.Normalize();
        return s;
    }

    /// <summary>Atomic write (temp file + replace) so a reader never sees a half-written file.</summary>
    public void Save(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        Normalize();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    public AppSettings Clone() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
}
