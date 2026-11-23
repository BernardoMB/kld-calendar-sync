using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace KldSync.Core.Claude;

public sealed class ClaudeAuthStatus
{
    public bool LoggedIn { get; set; }
    public string? AuthMethod { get; set; }
    public string? Account { get; set; }
    public string? SubscriptionType { get; set; }
    public DateTimeOffset? LoginExpiresAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>Thin wrapper around the standalone Claude Code CLI, always using the app's isolated config dir.</summary>
public sealed class ClaudeCli
{
    public const string SearchSuffix = "outlook_calendar_search";
    public const string GetMeSuffix = "get_me";

    /// <summary>Other claude.ai connector servers: always denied wholesale.</summary>
    public static readonly string[] OtherServerPrefixes =
    {
        "mcp__claude_ai_Gmail", "mcp__claude_ai_Google_Calendar", "mcp__claude_ai_Google_Drive", "mcp__claude_ai_Claude_Docs",
    };

    private readonly Func<AppSettings> _settings;
    private readonly ILogger _log;

    public ClaudeCli(Func<AppSettings> settings, ILogger log)
    {
        _settings = settings;
        _log = log;
    }

    public static string? DetectClaudePath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var candidates = new List<string>();
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            candidates.Add(Path.Combine(dir.Trim(), "claude.exe"));
        }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        candidates.Add(Path.Combine(profile, ".local", "bin", "claude.exe"));
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        candidates.Add(Path.Combine(appData, "npm", "claude.cmd"));
        return candidates.FirstOrDefault(File.Exists);
    }

    public string ClaudePath => DetectClaudePath(_settings().ClaudePath)
        ?? throw new InvalidOperationException("claude.exe not found. Install the Claude Code CLI and set its path in Settings.");

    public static void ApplyEnvironment(ProcessStartInfo psi)
    {
        psi.Environment["CLAUDE_CONFIG_DIR"] = AppPaths.ClaudeConfigDir;
        psi.Environment["MCP_CONNECTION_NONBLOCKING"] = "false";
        psi.Environment["DISABLE_AUTOUPDATER"] = "1";
        psi.Environment.Remove("ANTHROPIC_API_KEY");
        psi.Environment.Remove("CLAUDECODE");
    }

    private ProcessStartInfo NewStartInfo(IEnumerable<string> args)
    {
        Directory.CreateDirectory(AppPaths.ClaudeWorkDir);
        var psi = new ProcessStartInfo(ClaudePath)
        {
            WorkingDirectory = AppPaths.ClaudeWorkDir,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        ApplyEnvironment(psi);
        return psi;
    }

    /// <summary>Runs a short CLI command (no LLM) and returns stdout.</summary>
    public async Task<(int Exit, string StdOut, string StdErr)> RunSimpleAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        using var p = new Process { StartInfo = NewStartInfo(args) };
        p.Start();
        p.StandardInput.Close();
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            TryKill(p);
            throw new TimeoutException("claude did not finish in time");
        }
        return (p.ExitCode, await outTask, await errTask);
    }

    public async Task<ClaudeAuthStatus> GetAuthStatusAsync(CancellationToken ct)
    {
        try
        {
            var (_, stdout, stderr) = await RunSimpleAsync(new[] { "auth", "status" }, TimeSpan.FromSeconds(60), ct);
            return ParseAuthStatus(stdout, stderr);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ClaudeAuthStatus { Error = ex.Message };
        }
    }

    public static ClaudeAuthStatus ParseAuthStatus(string stdout, string stderr)
    {
        var s = new ClaudeAuthStatus();
        var start = stdout.IndexOf('{');
        var end = stdout.LastIndexOf('}');
        if (start < 0 || end <= start) { s.Error = (stdout + " " + stderr).Trim(); return s; }
        try
        {
            var o = JsonNode.Parse(stdout[start..(end + 1)]) as JsonObject;
            s.LoggedIn = o?["loggedIn"]?.GetValue<bool>() ?? false;
            s.AuthMethod = (string?)o?["authMethod"];
            s.SubscriptionType = (string?)o?["subscriptionType"];
            s.Account = (string?)o?["email"] ?? (string?)o?["account"]?["email"] ?? (string?)o?["emailAddress"] ?? (string?)o?["oauthAccount"]?["emailAddress"];
            var exp = o?["loginExpiresAt"];
            if (exp is JsonValue v)
            {
                if (v.TryGetValue<long>(out var ms)) s.LoginExpiresAt = ms > 10_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : DateTimeOffset.FromUnixTimeSeconds(ms);
                else if (v.TryGetValue<string>(out var str) && DateTimeOffset.TryParse(str, out var dto)) s.LoginExpiresAt = dto;
            }
        }
        catch (System.Text.Json.JsonException ex) { s.Error = ex.Message; }
        return s;
    }

    /// <summary>
    /// Starts a -p run, reads just the system/init event (tool list), then kills the process before any model work
    /// is needed. Used to discover tool names and build the deny list. Costs no completion.
    /// </summary>
    public async Task<ClaudeRunResult> DiscoverToolsAsync(CancellationToken ct)
    {
        var args = new List<string> { "-p", "Reply with exactly: OK", "--output-format", "stream-json", "--verbose",
            "--model", _settings().ClaudeModel, "--tools", "", "--no-session-persistence", "--setting-sources", "",
            "--disable-slash-commands", "--max-turns", "1", "--disallowedTools" };
        args.AddRange(OtherServerPrefixes);
        var result = new ClaudeRunResult();
        await RunStreamAsync(args, SearchSuffix, result, stopAfterInit: true, TimeSpan.FromSeconds(120), ct);
        return result;
    }

    /// <summary>Runs one narrow -p job that may call exactly one tool, streaming and parsing the output.</summary>
    public async Task<ClaudeRunResult> RunToolJobAsync(string prompt, string allowedTool, IEnumerable<string> deny, int maxTurns, CancellationToken ct)
    {
        var s = _settings();
        var args = new List<string>
        {
            "-p", prompt,
            "--output-format", "stream-json", "--verbose",
            "--model", s.ClaudeModel, "--effort", s.ClaudeEffort,
            "--tools", "",
            "--allowedTools", allowedTool,
            "--no-session-persistence", "--setting-sources", "", "--disable-slash-commands",
            "--max-turns", maxTurns.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--disallowedTools",
        };
        args.AddRange(OtherServerPrefixes);
        args.AddRange(deny.Where(d => d != allowedTool));
        var suffix = allowedTool[(allowedTool.LastIndexOf("__", StringComparison.Ordinal) + 2)..];
        var result = new ClaudeRunResult();
        await RunStreamAsync(args, suffix, result, stopAfterInit: false, TimeSpan.FromSeconds(s.ClaudeTimeoutSeconds), ct);
        return result;
    }

    private async Task RunStreamAsync(List<string> args, string targetSuffix, ClaudeRunResult result, bool stopAfterInit, TimeSpan timeout, CancellationToken ct)
    {
        using var p = new Process { StartInfo = NewStartInfo(args) };
        var stderr = new System.Text.StringBuilder();
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null && stderr.Length < 8000) stderr.AppendLine(e.Data); };
        p.Start();
        p.StandardInput.Close(); // stdin closed: the CLI otherwise waits 3 s for input
        p.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var useIds = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            while (await p.StandardOutput.ReadLineAsync(cts.Token) is { } line)
            {
                ClaudeStreamParser.ParseLine(result, line, targetSuffix, useIds);
                if (stopAfterInit && result.SawInit) { TryKill(p); break; }
            }
            if (!stopAfterInit) await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(p);
            result.ResultSubtype ??= "timeout";
            result.ResultIsError = true;
        }
        catch
        {
            TryKill(p);
            throw;
        }
        finally
        {
            CleanupProjects();
        }
        if (stderr.Length > 0) _log.LogDebug("claude stderr: {Err}", stderr.ToString().Trim());
        if (!stopAfterInit && result.ResultSubtype is null)
        {
            result.ResultIsError = true;
            result.ResultSubtype = "no_result";
            var err = stderr.ToString();
            result.ResultText = err.Length > 400 ? err[..400] : err;
            if (err.Contains("login", StringComparison.OrdinalIgnoreCase) || err.Contains("auth", StringComparison.OrdinalIgnoreCase))
                result.AuthError ??= result.ResultText;
        }
    }

    /// <summary>--no-session-persistence still leaves projects\&lt;cwd-slug&gt; folders behind.</summary>
    public static void CleanupProjects()
    {
        try
        {
            var dir = Path.Combine(AppPaths.ClaudeConfigDir, "projects");
            if (Directory.Exists(dir))
                foreach (var d in Directory.GetDirectories(dir)) Directory.Delete(d, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }
}
