using System.Text.Json.Nodes;
using KldSync.Core.Claude;

namespace KldSync.Tests;

public class ParserTests
{
    private const string Tool = "mcp__claude_ai_Microsoft_365__outlook_calendar_search";

    private static string Init(params string[] tools) => new JsonObject
    {
        ["type"] = "system", ["subtype"] = "init",
        ["tools"] = new JsonArray(tools.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
        ["mcp_servers"] = new JsonArray(new JsonObject { ["name"] = "claude.ai Microsoft 365", ["status"] = "connected" }),
    }.ToJsonString();

    private static string ToolUse(string id) => new JsonObject
    {
        ["type"] = "assistant",
        ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = Tool, ["input"] = new JsonObject() }) },
    }.ToJsonString();

    private static string ToolResult(string id, params string[] blocks) => new JsonObject
    {
        ["type"] = "user",
        ["message"] = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "tool_result", ["tool_use_id"] = id,
                ["content"] = new JsonArray(blocks.Select(b => (JsonNode)new JsonObject { ["type"] = "text", ["text"] = b }).ToArray()),
            }),
        },
    }.ToJsonString();

    private static string EventJson(string id) =>
        $$"""{"id":"{{id}}","subject":"S {{id}}","start":{"dateTime":"2026-11-23T14:30:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2026-11-23T15:00:00.0000000","timeZone":"UTC"},"isAllDay":false,"isCancelled":false,"showAs":"busy","location":"Teams","attendees":[{"a":1}]}""";

    private const string Result = """{"type":"result","subtype":"success","is_error":false,"num_turns":3,"result":"DONE 2","total_cost_usd":0.016,"usage":{"input_tokens":10,"output_tokens":20,"cache_creation_input_tokens":300,"cache_read_input_tokens":4000}}""";
    private const string Rate = """{"type":"rate_limit_event","rate_limit_info":{"unifiedWindows":{"five_hour":{"utilization":0.19,"resets_at":1795000000,"status":"allowed"},"seven_day":{"utilization":0.4}}}}""";

    [Fact]
    public void ValidStream_TwoPages()
    {
        var lines = new[]
        {
            Init(Tool, "mcp__claude_ai_Microsoft_365__get_me"),
            ToolUse("t1"),
            ToolResult("t1", EventJson("a"), EventJson("b"), """{"moreResults":true,"nextOffset":2,"totalResultCount":3,"note":"x"}"""),
            ToolUse("t2"),
            ToolResult("t2", EventJson("c"), """{"totalResultCount":3}"""),
            Rate,
            Result,
        };
        var run = ClaudeStreamParser.Parse(lines, "outlook_calendar_search");
        Assert.True(run.SawInit);
        Assert.Equal("success", run.ResultSubtype);
        Assert.Equal(4330, run.Usage.TotalTokens);
        Assert.Equal(0.19, run.RateWindows.Single(w => w.Name == "five_hour").Utilization);
        var f = ClaudeStreamParser.ExtractEvents(run);
        Assert.True(f.Complete, f.Error);
        Assert.Equal(3, f.Events.Count);
        Assert.Equal(2, f.Pages);
        Assert.Equal(3, f.TotalResultCount);
    }

    [Fact]
    public void ProseAroundJson_IsTolerated()
    {
        var lines = new[]
        {
            Init(Tool), ToolUse("t1"),
            ToolResult("t1", "Here is the event:\n" + EventJson("a") + "\nthanks", "Footer: {\"totalResultCount\":1} end"),
            Result,
        };
        var f = ClaudeStreamParser.ExtractEvents(ClaudeStreamParser.Parse(lines, "outlook_calendar_search"));
        Assert.True(f.Complete, f.Error);
        Assert.Single(f.Events);
    }

    [Fact]
    public void PageAsJsonArray_IsExpanded()
    {
        var lines = new[] { Init(Tool), ToolUse("t1"), ToolResult("t1", "[" + EventJson("a") + "," + EventJson("b") + ",{\"totalResultCount\":2}]"), Result };
        var f = ClaudeStreamParser.ExtractEvents(ClaudeStreamParser.Parse(lines, "outlook_calendar_search"));
        Assert.True(f.Complete, f.Error);
        Assert.Equal(2, f.Events.Count);
    }

    [Fact]
    public void MalformedJson_IsAnError()
    {
        var lines = new[] { Init(Tool), ToolUse("t1"), ToolResult("t1", "{\"id\":\"a\",\"subject\":", "{\"totalResultCount\":1}"), Result };
        var f = ClaudeStreamParser.ExtractEvents(ClaudeStreamParser.Parse(lines, "outlook_calendar_search"));
        Assert.False(f.Complete);
        Assert.NotNull(f.Error);
    }

    [Fact]
    public void CountMismatch_IsAnError()
    {
        var lines = new[] { Init(Tool), ToolUse("t1"), ToolResult("t1", EventJson("a"), "{\"totalResultCount\":5}"), Result };
        var f = ClaudeStreamParser.ExtractEvents(ClaudeStreamParser.Parse(lines, "outlook_calendar_search"));
        Assert.False(f.Complete);
        Assert.Contains("totalResultCount", f.Error);
    }

    [Fact]
    public void StoppedBeforeLastPage_IsAnError()
    {
        var lines = new[] { Init(Tool), ToolUse("t1"), ToolResult("t1", EventJson("a"), "{\"moreResults\":true,\"nextOffset\":1,\"totalResultCount\":2}"), Result };
        var f = ClaudeStreamParser.ExtractEvents(ClaudeStreamParser.Parse(lines, "outlook_calendar_search"));
        Assert.False(f.Complete);
    }

    [Fact]
    public void NoToolCall_IsAnError()
    {
        var f = ClaudeStreamParser.ExtractEvents(ClaudeStreamParser.Parse(new[] { Init(Tool), Result, "garbage line" }, "outlook_calendar_search"));
        Assert.False(f.Complete);
    }

    [Fact]
    public void ModelText_IsNeverUsedAsData()
    {
        // Event JSON typed by the model in an assistant text block must be ignored.
        var assistantText = new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = EventJson("fake") }) },
        }.ToJsonString();
        var lines = new[] { Init(Tool), assistantText, ToolUse("t1"), ToolResult("t1", EventJson("a"), "{\"totalResultCount\":1}"), Result };
        var f = ClaudeStreamParser.ExtractEvents(ClaudeStreamParser.Parse(lines, "outlook_calendar_search"));
        Assert.Equal(new[] { "a" }, f.Events.Select(e => e.Id));
    }

    [Fact]
    public void PersistedOutput_FlagsTruncation()
    {
        var lines = new[] { Init(Tool), ToolUse("t1"), ToolResult("t1", "<persisted-output> saved to file"), Result };
        Assert.True(ClaudeStreamParser.Parse(lines, "outlook_calendar_search").OutputTruncated);
    }

    [Fact]
    public void AuthStatus_Parses()
    {
        var s = ClaudeCli.ParseAuthStatus("""{"loggedIn":true,"authMethod":"claude.ai","email":"me@example.com","subscriptionType":"pro","loginExpiresAt":"2026-12-20T00:00:00Z"}""", "");
        Assert.True(s.LoggedIn);
        Assert.Equal("me@example.com", s.Account);
        Assert.Equal(2026, s.LoginExpiresAt!.Value.Year);
        Assert.False(ClaudeCli.ParseAuthStatus("""{"loggedIn":false}""", "").LoggedIn);
    }
}
