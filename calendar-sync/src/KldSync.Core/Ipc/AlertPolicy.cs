namespace KldSync.Core.Ipc;

public enum AlertAction { Hide, Show }

/// <summary>
/// When the tray's persistent alert is visible. A problem shows the alert. Dismiss hides it until the problem
/// changes, is fixed and comes back, or <paramref name="reminderAfter"/> passes while it is still unresolved.
/// </summary>
public static class AlertPolicy
{
    public static AlertAction Decide(string? problemCode, string? dismissedCode, DateTime dismissedAtUtc, DateTime nowUtc, TimeSpan reminderAfter)
    {
        if (problemCode is null) return AlertAction.Hide;
        if (problemCode == dismissedCode && nowUtc - dismissedAtUtc < reminderAfter) return AlertAction.Hide;
        return AlertAction.Show;
    }
}
