using System.Diagnostics;
using System.ServiceProcess;
using KldSync.Core;
using KldSync.Core.Claude;

namespace KldSync.Tray;

internal static class Helpers
{
    public static Icon AppIcon { get; } = LoadIcon();

    private static Icon LoadIcon()
    {
        using var s = typeof(Helpers).Assembly.GetManifestResourceStream("kld.ico");
        return s is null ? SystemIcons.Application : new Icon(s);
    }

    public static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    /// <summary>The tray runs as the user, so it can find claude.exe in the user's profile and tell the service (SYSTEM) where it is.</summary>
    public static string? EnsureClaudePathInSettings()
    {
        var s = AppSettings.Load();
        var detected = ClaudeCli.DetectClaudePath(s.ClaudePath);
        if (detected is not null && detected != s.ClaudePath)
        {
            try
            {
                s.ClaudePath = detected;
                s.Save();
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return detected;
    }

    private static ProcessStartInfo ClaudeStartInfo(string claude, bool visible, params string[] args)
    {
        var psi = new ProcessStartInfo(claude)
        {
            UseShellExecute = false,
            CreateNoWindow = !visible,
            WorkingDirectory = AppPaths.ClaudeWorkDir,
        };
        Directory.CreateDirectory(AppPaths.ClaudeWorkDir);
        foreach (var a in args) psi.ArgumentList.Add(a);
        ClaudeCli.ApplyEnvironment(psi);
        return psi;
    }

    /// <summary>Interactive login in a VISIBLE console (the CLI may ask to paste a code). Returns when the console closes.</summary>
    public static async Task RunClaudeLoginAsync(string claude)
    {
        // A small script in a visible console: cmd's own quoting rules make a one-line `cmd /c` fragile.
        Directory.CreateDirectory(AppPaths.ClaudeWorkDir);
        var script = Path.Combine(Path.GetTempPath(), "kld-claude-login.cmd");
        File.WriteAllText(script, string.Join("\r\n",
            "@echo off",
            "title Claude login - KLD Calendar Sync",
            "echo Log in to Claude with your Pro subscription.",
            "echo Approve the login in the browser. If the browser shows a code, paste it here and press Enter.",
            "echo.",
            $"\"{claude}\" auth login --claudeai",
            "echo.",
            $"\"{claude}\" auth status",
            "echo.",
            "echo You can close this window (it closes by itself in 10 seconds).",
            "timeout /t 10 >nul",
            ""));
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = AppPaths.ClaudeWorkDir,
            Arguments = $"/c \"\"{script}\"\"",
        };
        ClaudeCli.ApplyEnvironment(psi);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
        try { File.Delete(script); } catch (IOException) { }
    }

    public static async Task<ClaudeAuthStatus> ClaudeStatusAsync(string claude)
    {
        var psi = ClaudeStartInfo(claude, false, "auth", "status");
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return ClaudeCli.ParseAuthStatus(await outTask, await errTask);
    }

    public static async Task ClaudeLogoutAsync(string claude)
    {
        var psi = ClaudeStartInfo(claude, false, "auth", "logout");
        psi.RedirectStandardInput = true;
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        await p.WaitForExitAsync();
    }

    public static ServiceControllerStatus? ServiceStatus()
    {
        try
        {
            using var sc = new ServiceController(AppPaths.ServiceName);
            return sc.Status;
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Starts the service if it is stopped. The installer grants the interactive user start/stop rights on it.</summary>
    public static async Task<string?> EnsureServiceRunningAsync()
    {
        try
        {
            using var sc = new ServiceController(AppPaths.ServiceName);
            if (sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending) return null;
            if (sc.Status == ServiceControllerStatus.StopPending)
                await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)));
            sc.Start();
            await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30)));
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.ServiceProcess.TimeoutException)
        {
            return ex.InnerException?.Message ?? ex.Message;
        }
    }

    public static string Ago(DateTime? utc)
    {
        if (utc is null) return "never";
        var local = utc.Value.ToLocalTime();
        return local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("yyyy-MM-dd HH:mm");
    }
}
