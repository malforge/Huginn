using System.Collections.Generic;
using System.Text.Json;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class SentrySessionsTests
{
    /// <summary>The organization sessions endpoint grouped by release.</summary>
    private const string Groups = """
        {
          "groups": [
            { "by": { "release": "app@4.12.1+1" },
              "totals": { "crash_free_rate(user)": 0.9812, "count_unique(user)": 2400 } },
            { "by": { "release": "app@4.12.0+412000" },
              "totals": { "crash_free_rate(user)": null, "count_unique(user)": 0 } }
          ]
        }
        """;

    private static Dictionary<string, ReleaseHealth> Parse()
    {
        using JsonDocument doc = JsonDocument.Parse(Groups);
        return SentryApiClient.ParseReleaseHealth(doc.RootElement);
    }

    [Fact]
    public void A_release_with_sessions_has_a_crash_free_rate_and_a_count_of_people()
    {
        ReleaseHealth health = Parse()["app@4.12.1+1"];

        Assert.Equal(0.9812, health.CrashFreeUsers!.Value, 4);
        Assert.Equal(2400, health.Users);
    }

    [Fact]
    public void A_release_without_sessions_has_no_rate_rather_than_a_perfect_one()
    {
        Assert.Null(Parse()["app@4.12.0+412000"].CrashFreeUsers);
    }

    [Fact]
    public void A_crash_free_rate_reads_as_a_percentage_with_its_people()
    {
        Assert.Equal("98.1% crash-free of 2,400 users", Parse()["app@4.12.1+1"].Summary);
    }
}
