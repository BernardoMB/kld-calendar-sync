using System.Globalization;
using System.Text.Json.Nodes;
using KldSync.Core.Models;
using KldSync.Core.Sync;
using Microsoft.Extensions.Logging;

namespace KldSync.Core.Claude;

public enum FetchFailure { None, NotConfigured, ConnectorUnavailable, AuthOrQuota, Incomplete, Other }

public sealed class M365FetchResult
{
    public List<M365Event> Events { get; init; } = new();
    public bool Success { get; init; }
    public FetchFailure Failure { get; init; }
    public string? Error { get; init; }
    public int Calls { get; init; }
    public ClaudeUsage? Usage { get; init; }
    public List<RateWindow> RateWindows { get; init; } = new();
}

public interface IM365Source
{
    /// <summary>Fetch every event in the window. Must be all-or-nothing: Success=false means no Google changes.</summary>
    Task<M365FetchResult> FetchAsync(SyncWindow window, CancellationToken ct);
}

/// <summary>The only M365 path: the claude.ai Microsoft 365 connector driven through one headless `claude -p` call.</summary>
public sealed class ClaudeConnectorM365Source : IM365Source
{
    private readonly ClaudeCli _cli;
    private readonly Func<AppSettings> _settings;
    private readonly Action<AppSettings> _saveSettings;
    private readonly ILogger _log;

    public ClaudeConnectorM365Source(ClaudeCli cli, Func<AppSettings> settings, Action<AppSettings> saveSettings, ILogger log)
    {
        _cli = cli;
        _settings = settings;
        _saveSettings = saveSettings;
        _log = log;
    }

    public static string BuildPrompt(SyncWindow w, int limit) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Call outlook_calendar_search with query \"*\", afterDateTime \"{w.StartUtc:yyyy-MM-ddTHH:mm:ssZ}\", beforeDateTime \"{w.EndUtc:yyyy-MM-ddTHH:mm:ssZ}\", limit {limit}, order \"oldest\", offset 0. If the last item of the result contains nextOffset, call it again with offset = nextOffset. Repeat until there is no nextOffset. Do not summarize or repeat any event data. When finished reply with exactly: DONE <number of calls made>");

    public async Task<M365FetchResult> FetchAsync(SyncWindow window, CancellationToken ct)
    {
        var s = _settings();
        if (s.DeniedTools.Count == 0) await RefreshToolNamesAsync(ct);

        var first = await RunOnceAsync(window, _settings().PageSize, ct);
        if (first.retryWithSmallerPage)
        {
            _log.LogWarning("A tool result was too large for the CLI; retrying the cycle once with limit {Limit}", s.FallbackPageSize);
            return (await RunOnceAsync(window, _settings().FallbackPageSize, ct)).result;
        }
        return first.result;
    }

    private async Task<(M365FetchResult result, bool retryWithSmallerPage)> RunOnceAsync(SyncWindow window, int limit, CancellationToken ct)
    {
        var s = _settings();
        var run = await _cli.RunToolJobAsync(BuildPrompt(window, limit), s.CalendarSearchTool, s.DeniedTools, s.ClaudeMaxTurns, ct);
        LearnFromInit(run, ClaudeCli.SearchSuffix);

        if (!run.SawInit)
            return (Fail(FetchFailure.Other, run.AuthError ?? run.ResultText ?? "claude produced no init event", run), false);
        if (run.AuthError is not null)
            return (Fail(FetchFailure.AuthOrQuota, run.AuthError, run), false);
        if (!run.InitTools.Any(t => t.EndsWith("__" + ClaudeCli.SearchSuffix, StringComparison.Ordinal)))
            return (Fail(FetchFailure.ConnectorUnavailable,
                "M365 connector not available (outlook_calendar_search missing from the CLI tool list). " + ServerSummary(run), run), false);
        if (run.OutputTruncated)
            return (Fail(FetchFailure.Incomplete, "Tool output was truncated by the CLI", run), limit > _settings().FallbackPageSize);

        var fetched = ClaudeStreamParser.ExtractEvents(run);
        _log.LogInformation("claude: result={Subtype} turns={Turns} calls={Calls} events={Events} total={Total} text={Text}",
            run.ResultSubtype, run.Usage.NumTurns, run.ToolUses.Count, fetched.Events.Count, fetched.TotalResultCount, run.ResultText);
        if (run.ResultSubtype != "success")
            return (Fail(FetchFailure.Incomplete, $"claude run ended with '{run.ResultSubtype}': {run.ResultText}", run), false);
        if (!fetched.Complete)
            return (Fail(FetchFailure.Incomplete, fetched.Error ?? "incomplete fetch", run), false);
        return (new M365FetchResult
        {
            Success = true,
            Events = fetched.Events,
            Calls = run.ToolResultPages.Count,
            Usage = run.Usage,
            RateWindows = run.RateWindows,
        }, false);
    }

    private static M365FetchResult Fail(FetchFailure f, string error, ClaudeRunResult run) => new()
    {
        Success = false,
        Failure = f,
        Error = error,
        Calls = run.ToolResultPages.Count,
        Usage = run.Usage,
        RateWindows = run.RateWindows,
    };

    private static string ServerSummary(ClaudeRunResult run) =>
        "MCP servers: " + string.Join(", ", run.McpServers.Select(kv => $"{kv.Key}={kv.Value}"));

    /// <summary>One get_me call through the connector. Returns the signed-in M365 account (UPN / mail).</summary>
    public async Task<(bool Ok, string? Account, string? Error, ClaudeUsage? Usage)> GetMeAsync(CancellationToken ct)
    {
        var s = _settings();
        if (s.DeniedTools.Count == 0) await RefreshToolNamesAsync(ct);
        s = _settings();
        var deny = s.DeniedTools.Append(s.CalendarSearchTool).ToList();
        var run = await _cli.RunToolJobAsync("Call get_me once with no arguments. Do not repeat its output. Then reply with exactly: DONE",
            s.GetMeTool, deny, 3, ct);
        LearnFromInit(run, ClaudeCli.GetMeSuffix);
        if (!run.SawInit) return (false, null, run.AuthError ?? run.ResultText ?? "claude produced no output", run.Usage);
        if (run.AuthError is not null) return (false, null, run.AuthError, run.Usage);
        if (!run.InitTools.Any(t => t.EndsWith("__" + ClaudeCli.GetMeSuffix, StringComparison.Ordinal)))
            return (false, null, "M365 connector not available in Claude. " + ServerSummary(run), run.Usage);
        if (run.ToolResultErrors.Count > 0) return (false, null, run.ToolResultErrors[0], run.Usage);
        foreach (var page in run.ToolResultPages)
        foreach (var block in page)
        foreach (var json in ClaudeStreamParser.SplitJsonObjects(block))
        {
            try
            {
                if (JsonNode.Parse(json) is JsonObject o)
                {
                    var acct = (string?)o["userPrincipalName"] ?? (string?)o["mail"] ?? (string?)o["email"] ?? (string?)o["displayName"];
                    if (acct is not null)
                    {
                        var mail = (string?)o["mail"];
                        return (true, mail is not null && mail != acct ? $"{acct} ({mail})" : acct, null, run.Usage);
                    }
                }
            }
            catch (System.Text.Json.JsonException) { }
        }
        return (false, null, "get_me returned no account", run.Usage);
    }

    /// <summary>Discovery run (killed right after init): learns exact tool names and the deny list.</summary>
    public async Task RefreshToolNamesAsync(CancellationToken ct)
    {
        var run = await _cli.DiscoverToolsAsync(ct);
        if (!run.SawInit) throw new InvalidOperationException("claude did not start (no init event). Is it logged in?");
        LearnFromInit(run, null);
    }

    /// <summary>Updates the cached tool names / deny list when init shows tools we have not seen before.</summary>
    private void LearnFromInit(ClaudeRunResult run, string? _)
    {
        if (!run.SawInit) return;
        var s = _settings().Clone();
        var changed = false;
        var search = run.InitTools.FirstOrDefault(t => t.StartsWith("mcp__", StringComparison.Ordinal) && t.EndsWith("__" + ClaudeCli.SearchSuffix, StringComparison.Ordinal));
        var getMe = run.InitTools.FirstOrDefault(t => t.StartsWith("mcp__", StringComparison.Ordinal) && t.EndsWith("__" + ClaudeCli.GetMeSuffix, StringComparison.Ordinal));
        if (search is not null && search != s.CalendarSearchTool) { s.CalendarSearchTool = search; changed = true; }
        if (getMe is not null && getMe != s.GetMeTool) { s.GetMeTool = getMe; changed = true; }

        // Deny every MCP tool of the M365 server except search and get_me (allowed per-run explicitly).
        var serverPrefix = s.CalendarSearchTool[..(s.CalendarSearchTool.LastIndexOf("__", StringComparison.Ordinal) + 2)];
        var unseen = run.InitTools
            .Where(t => t.StartsWith(serverPrefix, StringComparison.Ordinal))
            .Where(t => t != s.CalendarSearchTool && t != s.GetMeTool)
            .Where(t => !s.DeniedTools.Contains(t))
            .ToList();
        if (unseen.Count > 0)
        {
            s.DeniedTools.AddRange(unseen);
            changed = true;
            _log.LogInformation("Learned {Count} connector tools to deny", unseen.Count);
        }
        if (changed) _saveSettings(s);
    }
}
