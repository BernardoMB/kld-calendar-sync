namespace KldSync.Tray;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\KldCalendarSyncTray", out var first);
        if (!first) return; // already running for this user session
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext(showWizard: args.Contains("--wizard", StringComparer.OrdinalIgnoreCase)));
    }
}
