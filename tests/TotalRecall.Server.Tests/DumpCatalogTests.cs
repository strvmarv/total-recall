// tests/TotalRecall.Server.Tests/DumpCatalogTests.cs
//
// Contract test for CatalogDumper.DumpLocalCatalogJson():
//   - output is valid JSON with shape { "tools": [...] }
//   - exactly 58 tools (local/sqlite mode registers 58: 47 core + 8 sqlite-only + 3 archive tools)
//   - contains memory_store and usage_status (always in local mode)
//   - does NOT contain skill_delete (cortex-only)

using System.Linq;
using System.Text.Json;
using TotalRecall.Server;
using Xunit;

namespace TotalRecall.Server.Tests;

public class DumpCatalogTests
{
    // The catalog is exactly the tools/list result shape: { "tools": [ {name, description, inputSchema}, ... ] }
    // Local/sqlite mode must expose memory_store and must NOT expose skill_delete (cortex-only).
    [Fact]
    public void LocalCatalog_HasExpectedShape()
    {
        var json = CatalogDumper.DumpLocalCatalogJson();
        using var doc = JsonDocument.Parse(json);
        var tools = doc.RootElement.GetProperty("tools");
        Assert.Equal(58, tools.GetArrayLength());

        var names = new System.Collections.Generic.HashSet<string>();
        foreach (var t in tools.EnumerateArray())
            names.Add(t.GetProperty("name").GetString()!);

        Assert.Contains("memory_store", names);
        Assert.Contains("usage_status", names);   // local registers usage/cache/skill
        Assert.Contains("transcript_search", names);
        Assert.Contains("transcript_get", names);
        Assert.Contains("transcript_sessions", names);
        Assert.Contains("task_create", names);
        Assert.Contains("panel_search", names);
        Assert.Contains("sync_review", names);
        Assert.DoesNotContain("skill_delete", names); // cortex-only
    }

    // Claude Code diverts a tool result above its default limit to a file, so six tools declare the
    // largest limit it allows: session_start and session_refresh, which return the session context,
    // memory_get, insights and panel_search, whose whole answers the panel reads, and sync_review, whose list can be
    // long. No other tool carries _meta:
    // a client that validates the tool list could reject "_meta": null.
    [Fact]
    public void LocalCatalog_DeclaresTheResultLimitOnTheLargeAnswerToolsOnly()
    {
        using var doc = JsonDocument.Parse(CatalogDumper.DumpLocalCatalogJson());

        var limited = 0;
        foreach (var tool in doc.RootElement.GetProperty("tools").EnumerateArray())
        {
            var name = tool.GetProperty("name").GetString();
            if (name is "session_start" or "session_refresh" or "memory_get" or "insights" or "panel_search" or "sync_review")
            {
                Assert.Equal(500000, tool.GetProperty("_meta").GetProperty("anthropic/maxResultSizeChars").GetInt32());
                limited++;
                if (name == "panel_search")
                    Assert.Equal(new[] { "app" }, tool.GetProperty("_meta").GetProperty("ui").GetProperty("visibility").EnumerateArray().Select(v => v.GetString()).ToArray());
            }
            else
            {
                Assert.False(tool.TryGetProperty("_meta", out _), $"{name} must not carry _meta");
            }
        }

        Assert.Equal(6, limited);
    }
}
