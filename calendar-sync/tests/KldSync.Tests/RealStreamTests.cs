using KldSync.Core.Claude;
using KldSync.Core.Sync;

namespace KldSync.Tests;

/// <summary>Runs only when KLD_SAMPLE_STREAM points at a captured stream-json file (never committed: it holds real data).</summary>
public class RealStreamTests
{
    [Fact]
    public void CapturedStream_ParsesCompletely()
    {
        var path = Environment.GetEnvironmentVariable("KLD_SAMPLE_STREAM");
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        var run = ClaudeStreamParser.Parse(File.ReadLines(path), "outlook_calendar_search");
        var f = ClaudeStreamParser.ExtractEvents(run);
        Assert.True(f.Complete, f.Error);
        Assert.Equal(f.TotalResultCount, f.Events.Count);
        Assert.Contains(run.RateWindows, w => w.Name == "five_hour" && w.Utilization is > 0 && w.ResetsAt is not null);
        var list = EventNormalizer.Prepare(f.Events, SyncWindow.FromNow(DateTime.UtcNow.AddMinutes(-5), 31), false);
        Console.WriteLine($"pages={f.Pages} events={f.Events.Count} total={f.TotalResultCount} prepared={list.Count} tokens={run.Usage.TotalTokens}");
        Assert.NotEmpty(list);
    }
}
