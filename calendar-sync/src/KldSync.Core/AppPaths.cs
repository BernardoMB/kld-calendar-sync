namespace KldSync.Core;

/// <summary>Well-known locations. Everything lives under %ProgramData%\KldCalendarSync.</summary>
public static class AppPaths
{
    public const string ServiceName = "KldCalendarSync";
    public const string PipeName = "KldCalendarSync";
    public const string ProductName = "KLD Calendar Sync";

    private static string? _overrideRoot;

    /// <summary>Tests can redirect the data root.</summary>
    public static void OverrideRoot(string? root) => _overrideRoot = root;

    public static string DataRoot => _overrideRoot ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KldCalendarSync");

    public static string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public static string LogDir => Path.Combine(DataRoot, "logs");
    public static string StateDb => Path.Combine(DataRoot, "state.db");
    public static string ClaudeConfigDir => Path.Combine(DataRoot, "claude");
    public static string ClaudeWorkDir => Path.Combine(DataRoot, "work");
    public static string GoogleClientFile => Path.Combine(DataRoot, "google_credentials.json");
    public static string GoogleTokenFile => Path.Combine(DataRoot, "google_token.bin");
}
