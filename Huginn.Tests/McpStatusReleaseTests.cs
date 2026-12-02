using System;
using System.IO;
using System.Text.Json.Nodes;
using Huginn.Services;
using Huginn.Services.Agent;
using Xunit;

namespace Huginn.Tests;

/// <summary>huginn_status read against the current releases rather than against all time.</summary>
[Collection(SettingsFile.Name)]
public sealed class McpStatusReleaseTests : IDisposable
{
    public McpStatusReleaseTests() => Directory.CreateDirectory(AppSettings.SettingsDir);

    public void Dispose()
    {
        try { File.Delete(SnapshotStore.Path); } catch { }
    }

    private static JsonObject Crash(string id, int recentUsers, bool? onCurrent, int day = 0, int week = 0) => new()
    {
        ["shortId"] = id,
        ["title"] = $"Crash {id}",
        ["kind"] = "crash",
        ["users"] = recentUsers,
        ["recentUsers"] = recentUsers,
        ["recentWindow"] = "14d",
        ["firstSeen"] = "2026-11-01T00:00:00Z",
        ["raised"] = false,
        ["muted"] = false,
        ["setAside"] = false,
        ["onCurrentRelease"] = onCurrent is null ? null : JsonValue.Create(onCurrent.Value),
        ["currentReleaseUsers24h"] = day,
        ["currentReleaseUsers7d"] = week,
        ["currentReleases"] = onCurrent == true ? "iOS 4.12.1" : "",
    };

    private static string Status(params JsonObject[] crashes)
    {
        JsonObject snapshot = new()
        {
            ["generatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["currentReleases"] = new JsonArray(
                new JsonObject { ["project"] = "mobile-app", ["platform"] = "iOS", ["version"] = "4.12.1", ["users"] = 40 },
                new JsonObject { ["project"] = "mobile-app", ["platform"] = "Android", ["version"] = "4.12.0", ["users"] = 300 }),
            ["crashes"] = new JsonArray([.. crashes]),
        };
        File.WriteAllText(SnapshotStore.Path, snapshot.ToJsonString());

        JsonObject request = new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "huginn_status", ["arguments"] = new JsonObject() },
        };
        JsonNode response = JsonNode.Parse(McpServer.Respond(request.ToJsonString())!)!;
        return response["result"]!["content"]![0]!["text"]!.GetValue<string>();
    }

    [Fact]
    public void Status_names_the_release_each_platform_is_on()
    {
        string status = Status();

        Assert.Contains("mobile-app: iOS 4.12.1, Android 4.12.0", status);
    }

    [Fact]
    public void A_crash_only_on_old_installs_is_counted_rather_than_listed_among_the_biggest()
    {
        string status = Status(Crash("OLD", 900, onCurrent: false), Crash("NOW", 10, onCurrent: true, day: 3, week: 8));

        Assert.DoesNotContain("Crash OLD", status);
        Assert.Contains("Crash NOW", status);
        Assert.Contains("1 seen only on older releases", status);
    }

    [Fact]
    public void The_biggest_crashes_are_ranked_by_reach_on_the_current_release()
    {
        string status = Status(
            Crash("WEEK", 50, onCurrent: true, day: 1, week: 30),
            Crash("TODAY", 20, onCurrent: true, day: 12, week: 14));

        Assert.True(status.IndexOf("Crash TODAY", StringComparison.Ordinal)
                    < status.IndexOf("Crash WEEK", StringComparison.Ordinal));
        Assert.Contains("12 on the current release in 24h, 14 in 7d (iOS 4.12.1)", status);
    }

    [Fact]
    public void A_big_crash_that_cannot_be_judged_is_not_sunk_below_a_tiny_judged_one()
    {
        string status = Status(
            Crash("TINY", 1, onCurrent: true, day: 1, week: 1),
            Crash("BIG", 2000, onCurrent: null));

        Assert.True(status.IndexOf("Crash BIG", StringComparison.Ordinal)
                    < status.IndexOf("Crash TINY", StringComparison.Ordinal));
    }

    [Fact]
    public void A_crash_that_cannot_be_judged_against_a_release_is_still_listed()
    {
        string status = Status(Crash("UNKNOWN", 5, onCurrent: null));

        Assert.Contains("Crash UNKNOWN", status);
    }
}
