using System.Text.Json;
using System.Text.Json.Nodes;
using KldSync.Core.Models;

namespace KldSync.Core.Claude;

public sealed class RateWindow
{
    public string Name { get; set; } = "";
    public double? Utilization { get; set; }
    public DateTimeOffset? ResetsAt { get; set; }
    public string? Status { get; set; }
}

public sealed class ClaudeUsage
{
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheCreationTokens { get; set; }
    public long CacheReadTokens { get; set; }
    public double CostUsd { get; set; }
    public int NumTurns { get; set; }
    public long DurationMs { get; set; }
    public long TotalTokens => InputTokens + OutputTokens + CacheCreationTokens + CacheReadTokens;
}

/// <summary>Everything the service extracts from one `claude -p --output-format stream-json --verbose` run.</summary>
public sealed class ClaudeRunResult
{
    public List<string> InitTools { get; } = new();
    public Dictionary<string, string> McpServers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool SawInit { get; set; }
    public List<string> ToolUses { get; } = new();
    /// <summary>Raw JSON text blocks of tool results for the target tool, in stream order.</summary>
    public List<List<string>> ToolResultPages { get; } = new();
    public List<string> ToolResultErrors { get; } = new();
    public List<RateWindow> RateWindows { get; } = new();
    public string? ResultSubtype { get; set; }
    public bool ResultIsError { get; set; }
    public string? ResultText { get; set; }
    public ClaudeUsage Usage { get; } = new();
    public List<string> UnparsedLines { get; } = new();
    public string? AuthError { get; set; }

    /// <summary>True if a tool result was replaced by the CLI (too large) — retry with a smaller page.</summary>
    public bool OutputTruncated { get; set; }
}

public sealed class FetchedEvents
{
    public List<M365Event> Events { get; } = new();
    public int Pages { get; set; }
    public int? TotalResultCount { get; set; }
    public bool Complete { get; set; }
    public string? Error { get; set; }
}

/// <summary>Parses the CLI stream. The event data is read from raw tool_result blocks, never from model text.</summary>
public static class ClaudeStreamParser
{
    private static readonly JsonSerializerOptions EventJson = new() { PropertyNameCaseInsensitive = true };

    public static ClaudeRunResult Parse(IEnumerable<string> lines, string targetToolSuffix)
    {
        var r = new ClaudeRunResult();
        var targetUseIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in lines) ParseLine(r, raw, targetToolSuffix, targetUseIds);
        return r;
    }

    public static void ParseLine(ClaudeRunResult r, string raw, string targetToolSuffix, HashSet<string> targetUseIds)
    {
        var line = raw.Trim();
        if (line.Length == 0) return;
        JsonNode? node;
        try { node = JsonNode.Parse(line); }
        catch (JsonException) { r.UnparsedLines.Add(Truncate(line)); return; }
        if (node is not JsonObject obj) return;

        switch ((string?)obj["type"])
        {
            case "system" when (string?)obj["subtype"] == "init":
                r.SawInit = true;
                if (obj["tools"] is JsonArray tools)
                    foreach (var t in tools) if (t is not null) r.InitTools.Add(t.ToString());
                if (obj["mcp_servers"] is JsonArray servers)
                    foreach (var s in servers.OfType<JsonObject>())
                        r.McpServers[(string?)s["name"] ?? "?"] = (string?)s["status"] ?? "?";
                break;

            case "assistant":
                foreach (var c in Content(obj))
                {
                    if ((string?)c["type"] != "tool_use") continue;
                    var name = (string?)c["name"] ?? "";
                    r.ToolUses.Add(name);
                    if (name.EndsWith(targetToolSuffix, StringComparison.Ordinal) && (string?)c["id"] is { } id)
                        targetUseIds.Add(id);
                }
                if (obj["error"] is JsonNode err) NoteError(r, err.ToString());
                break;

            case "user":
                foreach (var c in Content(obj))
                {
                    if ((string?)c["type"] != "tool_result") continue;
                    var useId = (string?)c["tool_use_id"];
                    if (useId is null || !targetUseIds.Contains(useId)) continue;
                    var blocks = TextBlocks(c["content"]);
                    if (c["is_error"]?.GetValue<bool>() == true)
                    {
                        r.ToolResultErrors.Add(Truncate(string.Join(" ", blocks)));
                        continue;
                    }
                    if (blocks.Any(b => b.Contains("persisted-output", StringComparison.OrdinalIgnoreCase) ||
                                        b.Contains("exceeds maximum", StringComparison.OrdinalIgnoreCase)))
                        r.OutputTruncated = true;
                    r.ToolResultPages.Add(blocks);
                }
                break;

            case "rate_limit_event":
                ParseRateLimit(r, obj["rate_limit_info"]);
                break;

            case "result":
                r.ResultSubtype = (string?)obj["subtype"];
                r.ResultIsError = obj["is_error"]?.GetValue<bool>() ?? false;
                r.ResultText = (string?)obj["result"];
                r.Usage.NumTurns = obj["num_turns"]?.GetValue<int>() ?? 0;
                r.Usage.DurationMs = obj["duration_ms"]?.GetValue<long>() ?? 0;
                r.Usage.CostUsd = obj["total_cost_usd"]?.GetValue<double>() ?? 0;
                if (obj["usage"] is JsonObject u)
                {
                    r.Usage.InputTokens = u["input_tokens"]?.GetValue<long>() ?? 0;
                    r.Usage.OutputTokens = u["output_tokens"]?.GetValue<long>() ?? 0;
                    r.Usage.CacheCreationTokens = u["cache_creation_input_tokens"]?.GetValue<long>() ?? 0;
                    r.Usage.CacheReadTokens = u["cache_read_input_tokens"]?.GetValue<long>() ?? 0;
                }
                if (r.ResultIsError && r.ResultText is { } txt) NoteError(r, txt);
                break;
        }
    }

    private static void NoteError(ClaudeRunResult r, string text)
    {
        var t = text.ToLowerInvariant();
        if (t.Contains("authentication") || t.Contains("not logged in") || t.Contains("/login") || t.Contains("oauth") ||
            t.Contains("invalid api key") || t.Contains("401") || t.Contains("usage limit") || t.Contains("rate limit") ||
            t.Contains("rate_limit") || t.Contains("limit reached"))
            r.AuthError ??= Truncate(text);
    }

    private static void ParseRateLimit(ClaudeRunResult r, JsonNode? info)
    {
        if (info is not JsonObject o) return;
        // Known shape: rate_limit_info.unifiedWindows = { "five_hour": { utilization, resets_at, status }, "seven_day": {...} }
        // Be lenient: accept an object map or an array of { name/type, utilization, resetsAt }.
        var windows = o["unifiedWindows"] ?? o["unified_windows"] ?? o["windows"];
        if (windows is JsonObject map)
        {
            foreach (var (name, val) in map) AddWindow(r, name, val);
        }
        else if (windows is JsonArray arr)
        {
            foreach (var w in arr.OfType<JsonObject>())
                AddWindow(r, (string?)w["name"] ?? (string?)w["type"] ?? (string?)w["rateLimitType"] ?? "?", w);
        }
        else if (o["rateLimitType"] is not null || o["utilization"] is not null)
        {
            AddWindow(r, (string?)o["rateLimitType"] ?? "?", o);
        }
    }

    private static void AddWindow(ClaudeRunResult r, string name, JsonNode? val)
    {
        if (val is not JsonObject w) return;
        var rw = new RateWindow { Name = name, Status = (string?)w["status"] };
        rw.Utilization = Num(w["utilization"]);
        var reset = w["resets_at"] ?? w["resetsAt"];
        if (reset is JsonValue rv)
        {
            if (rv.TryGetValue<long>(out var epoch)) rw.ResetsAt = DateTimeOffset.FromUnixTimeSeconds(epoch);
            else if (rv.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, out var dto)) rw.ResetsAt = dto;
        }
        r.RateWindows.RemoveAll(x => x.Name == name);
        r.RateWindows.Add(rw);
    }

    private static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }

    private static IEnumerable<JsonObject> Content(JsonObject obj) =>
        obj["message"]?["content"] is JsonArray a ? a.OfType<JsonObject>() : Enumerable.Empty<JsonObject>();

    private static List<string> TextBlocks(JsonNode? content)
    {
        var list = new List<string>();
        if (content is JsonArray arr)
        {
            foreach (var b in arr.OfType<JsonObject>())
                if ((string?)b["type"] == "text" && (string?)b["text"] is { } t) list.Add(t);
        }
        else if (content is JsonValue v && v.TryGetValue<string>(out var s))
        {
            list.Add(s);
        }
        return list;
    }

    /// <summary>
    /// Turns the raw tool_result pages into events. Each text block is one JSON object: an event if it has "id",
    /// otherwise the paging footer. Tolerates prose around the JSON and a page delivered as one JSON array.
    /// </summary>
    public static FetchedEvents ExtractEvents(ClaudeRunResult run)
    {
        var f = new FetchedEvents();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        PageFooter? lastFooter = null;
        foreach (var page in run.ToolResultPages)
        {
            f.Pages++;
            PageFooter? pageFooter = null;
            foreach (var block in page)
            {
                foreach (var objText in SplitJsonObjects(block))
                {
                    JsonObject? o;
                    try { o = JsonNode.Parse(objText) as JsonObject; }
                    catch (JsonException) { o = null; }
                    if (o is null) { f.Error ??= "Malformed JSON in tool result"; continue; }
                    if (o.ContainsKey("id"))
                    {
                        var ev = o.Deserialize<M365Event>(EventJson);
                        if (ev?.Id is { Length: > 0 } && ids.Add(ev.Id)) f.Events.Add(ev);
                    }
                    else if (o.ContainsKey("totalResultCount") || o.ContainsKey("nextOffset") || o.ContainsKey("moreResults"))
                    {
                        pageFooter = new PageFooter
                        {
                            MoreResults = o["moreResults"]?.GetValue<bool>() ?? false,
                            NextOffset = o["nextOffset"]?.GetValue<int>(),
                            TotalResultCount = o["totalResultCount"]?.GetValue<int>(),
                        };
                    }
                }
            }
            if (pageFooter is null) f.Error ??= $"Page {f.Pages} has no paging footer";
            lastFooter = pageFooter ?? lastFooter;
        }

        f.TotalResultCount = lastFooter?.TotalResultCount;
        if (run.ToolResultPages.Count == 0) f.Error ??= "The calendar search tool was never called";
        else if (lastFooter is null) f.Error ??= "No paging footer";
        else if (lastFooter.NextOffset is not null || lastFooter.MoreResults) f.Error ??= "Paging stopped before the last page";
        else if (lastFooter.TotalResultCount is int total && total != f.Events.Count)
            f.Error ??= $"Collected {f.Events.Count} unique events but totalResultCount is {total}";
        f.Complete = f.Error is null;
        return f;
    }

    /// <summary>Extracts top-level JSON values ({...} or [...] of objects) from text that may have prose around it.</summary>
    public static IEnumerable<string> SplitJsonObjects(string text)
    {
        var results = new List<string>();
        int depth = 0, start = -1;
        bool inString = false, escape = false;
        char open = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escape) escape = false;
                else if (ch == '\\') escape = true;
                else if (ch == '"') inString = false;
                continue;
            }
            if (depth == 0)
            {
                if (ch is '{' or '[') { open = ch; start = i; depth = 1; }
                continue;
            }
            if (ch == '"') inString = true;
            else if (ch is '{' or '[') depth++;
            else if (ch is '}' or ']')
            {
                depth--;
                if (depth == 0 && start >= 0)
                {
                    var chunk = text[start..(i + 1)];
                    if (open == '[')
                    {
                        // A page given as one array: expand its objects.
                        try
                        {
                            if (JsonNode.Parse(chunk) is JsonArray arr)
                            {
                                foreach (var item in arr.OfType<JsonObject>()) results.Add(item.ToJsonString());
                                start = -1;
                                continue;
                            }
                        }
                        catch (JsonException) { /* fall through and report as malformed */ }
                    }
                    results.Add(chunk);
                    start = -1;
                }
            }
        }
        if (depth != 0 && start >= 0) results.Add(text[start..]); // unterminated: reported as malformed by the caller
        return results;
    }

    private static string Truncate(string s) => s.Length > 400 ? s[..400] + "…" : s;
}
