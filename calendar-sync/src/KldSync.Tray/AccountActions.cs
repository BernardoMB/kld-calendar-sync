using KldSync.Core;
using KldSync.Core.Google;
using KldSync.Core.Ipc;

namespace KldSync.Tray;

/// <summary>Login/check flows shared by the wizard and the Settings window.</summary>
internal static class AccountActions
{
    public const string ConnectorsUrl = "https://claude.ai/settings/connectors";

    /// <summary>Visible console login; then `claude auth status`. Returns a human-readable result.</summary>
    public static async Task<(bool Ok, string Text)> ClaudeLoginAsync(TrayContext tray, IWin32Window owner, bool logoutFirst)
    {
        var claude = Helpers.EnsureClaudePathInSettings();
        if (claude is null)
            return (false, "claude.exe not found. Install it with: irm https://claude.ai/install.ps1 | iex");
        if (logoutFirst) await Helpers.ClaudeLogoutAsync(claude);
        while (true)
        {
            await Helpers.RunClaudeLoginAsync(claude);
            var st = await Helpers.ClaudeStatusAsync(claude);
            if (st.LoggedIn)
            {
                await tray.SendAsync(MessageTypes.CheckClaude, quiet: true, timeout: TimeSpan.FromSeconds(90));
                return (true, $"Logged in{(st.Account is null ? "" : " as " + st.Account)} ({st.SubscriptionType ?? st.AuthMethod})");
            }
            var again = MessageBox.Show(owner,
                "Claude is not logged in yet (the console may have closed before the code was pasted).\n\nTry again?",
                "Claude login", MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning);
            if (again != DialogResult.Retry) return (false, "Not logged in");
        }
    }

    /// <summary>One get_me call through Claude (via the service). Returns the M365 account.</summary>
    public static async Task<(bool Ok, string Text)> CheckM365Async(TrayContext tray)
    {
        var r = await tray.SendAsync(MessageTypes.CheckM365, quiet: true, timeout: TimeSpan.FromMinutes(4));
        if (r is null) return (false, "Service not reachable");
        return r.Ok ? (true, r.Text ?? "OK") : (false, r.Error ?? "Not available");
    }

    public static void OpenConnectors(IWin32Window owner, bool changeAccount)
    {
        Helpers.OpenUrl(ConnectorsUrl);
        MessageBox.Show(owner,
            changeAccount
                ? "In the page that just opened (claude.ai → Settings → Connectors):\n\n1. Find \"Microsoft 365\" and click Disconnect.\n2. Click Connect and sign in with the Microsoft account you want to sync.\n3. Come back here and click \"Check\"."
                : "In the page that just opened (claude.ai → Settings → Connectors):\n\n1. Find \"Microsoft 365\" and click Connect.\n2. Sign in with your corporate Microsoft account and accept.\n3. Come back here and click \"Check again\".",
            "Microsoft 365 connector", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    public static async Task<(bool Ok, string Text)> AuthorizeGoogleAsync(TrayContext tray)
    {
        if (!File.Exists(AppPaths.GoogleClientFile))
            return (false, "google_credentials.json is missing from " + AppPaths.DataRoot);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await GoogleAuth.AuthorizeInteractiveAsync(cts.Token);
        }
        catch (Exception ex)
        {
            return (false, "Authorization failed: " + ex.Message);
        }
        await tray.SendAsync(MessageTypes.ReloadSettings, quiet: true, timeout: TimeSpan.FromSeconds(90));
        var r = await tray.SendAsync(MessageTypes.CheckGoogle, quiet: true, timeout: TimeSpan.FromSeconds(60));
        return r is { Ok: true } ? (true, "Authorized") : (false, r?.Error ?? "Service not reachable");
    }
}
