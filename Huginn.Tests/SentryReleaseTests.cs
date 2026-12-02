using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class SentryReleaseTests
{
    [Fact]
    public void A_mobile_release_splits_into_package_version_and_build()
    {
        SentryRelease release = SentryRelease.Parse("com.example.app@4.12.1+412001");

        Assert.Equal("com.example.app", release.Package);
        Assert.Equal("4.12.1", release.Version);
        Assert.Equal("412001", release.Build);
    }

    [Fact]
    public void A_release_without_package_or_build_is_all_version()
    {
        SentryRelease release = SentryRelease.Parse("2.3.4");

        Assert.Equal("", release.Package);
        Assert.Equal("2.3.4", release.Version);
        Assert.Equal("", release.Build);
    }

    [Fact]
    public void Versions_compare_numerically_rather_than_as_text()
    {
        Assert.True(SentryRelease.Parse("app@4.10.0+1").CompareTo(SentryRelease.Parse("app@4.9.3+1")) > 0);
    }

    [Fact]
    public void A_prerelease_is_older_than_the_release_it_leads_to()
    {
        Assert.True(SentryRelease.Parse("app@4.12.1+1").CompareTo(SentryRelease.Parse("app@4.12.1-beta.1+1")) > 0);
        Assert.True(SentryRelease.Parse("app@4.12.10+1").CompareTo(SentryRelease.Parse("app@4.12.9-beta+1")) > 0);
    }

    [Fact]
    public void A_later_build_of_the_same_version_is_newer()
    {
        Assert.True(SentryRelease.Parse("app@4.12.0+12").CompareTo(SentryRelease.Parse("app@4.12.0+9")) > 0);
    }

    /// <summary>
    /// The errors dataset grouped by project, release and operating system, as the organization
    /// events endpoint returns it.
    /// </summary>
    private const string Rows = """
        {
          "data": [
            { "project": "mobile-app", "release": "app@4.11.2+1", "os.name": "iOS", "count_unique(user)": 900 },
            { "project": "mobile-app", "release": "app@4.12.1+1", "os.name": "iOS", "count_unique(user)": 40 },
            { "project": "mobile-app", "release": "app@4.12.0+412000", "os.name": "Android", "count_unique(user)": 300 },
            { "project": "mobile-app", "release": "app@4.11.0+411000", "os.name": "Android", "count_unique(user)": 500 },
            { "project": "mobile-app", "release": "", "os.name": "Android", "count_unique(user)": 5 },
            { "project": "mobile-app", "release": "app@4.13.0+1", "os.name": "", "count_unique(user)": 2 },
            { "project": "backend", "release": "app@4.14.0+1", "os.name": "iOS", "count_unique(user)": 1 }
          ]
        }
        """;

    private static List<CurrentRelease> Current()
    {
        using JsonDocument doc = JsonDocument.Parse(Rows);
        return SentryMonitor.PickCurrentReleases(SentryApiClient.ParseReleaseRows(doc.RootElement, ["mobile-app"]));
    }

    [Fact]
    public void The_current_release_per_platform_is_the_newest_seen_not_the_most_used()
    {
        List<CurrentRelease> current = Current();

        Assert.Equal("app@4.12.1+1", current.Single(c => c.Platform == "iOS").Release);
        Assert.Equal("app@4.12.0+412000", current.Single(c => c.Platform == "Android").Release);
    }

    [Fact]
    public void A_newer_build_only_testers_run_is_not_the_current_release()
    {
        const string rows = """
            {
              "data": [
                { "project": "mobile-app", "release": "app@4.13.0+1", "os.name": "iOS", "count_unique(user)": 1 },
                { "project": "mobile-app", "release": "app@4.12.1+1", "os.name": "iOS", "count_unique(user)": 600 }
              ]
            }
            """;
        using JsonDocument doc = JsonDocument.Parse(rows);

        CurrentRelease current = Assert.Single(
            SentryMonitor.PickCurrentReleases(SentryApiClient.ParseReleaseRows(doc.RootElement, ["mobile-app"])));

        Assert.Equal("4.12.1", current.Version);
    }

    [Fact]
    public void Rows_without_a_release_or_a_platform_and_unwatched_projects_are_left_out()
    {
        List<CurrentRelease> current = Current();

        Assert.Equal(2, current.Count);
        Assert.All(current, c => Assert.Equal("mobile-app", c.Project));
    }

    [Fact]
    public void A_current_release_says_how_many_people_it_has_reached()
    {
        Assert.Equal(40, Current().Single(c => c.Platform == "iOS").Users);
    }

    [Fact]
    public void A_current_release_reads_as_platform_and_version()
    {
        Assert.Equal("iOS 4.12.1", Current().Single(c => c.Platform == "iOS").Label);
    }

    /// <summary>Two apps reporting to one project, e.g. a demo and an education build.</summary>
    private const string TwoApps = """
        {
          "data": [
            { "project": "demo", "release": "app.demo@4.12.0+1", "os.name": "iOS", "count_unique(user)": 3 },
            { "project": "demo", "release": "app.edu@4.11.0+1", "os.name": "iOS", "count_unique(user)": 1 }
          ]
        }
        """;

    [Fact]
    public void Each_app_in_a_project_has_its_own_current_release_named_by_its_package()
    {
        using JsonDocument doc = JsonDocument.Parse(TwoApps);
        List<CurrentRelease> current =
            SentryMonitor.PickCurrentReleases(SentryApiClient.ParseReleaseRows(doc.RootElement, ["demo"]));

        Assert.Equal(["app.demo iOS 4.12.0", "app.edu iOS 4.11.0"], current.Select(c => c.Label).Order());
    }

    [Fact]
    public void An_app_whose_newest_release_is_months_old_is_retired_and_no_longer_current()
    {
        System.DateTimeOffset now = new(2026, 12, 2, 10, 0, 0, System.TimeSpan.Zero);
        const string rows = """
            {
              "data": [
                { "project": "mobile-app", "release": "app@4.12.1+1", "os.name": "iOS", "count_unique(user)": 500 },
                { "project": "mobile-app", "release": "Legacy@1.0.3+abc1234", "os.name": "iOS", "count_unique(user)": 3 }
              ]
            }
            """;
        using JsonDocument doc = JsonDocument.Parse(rows);
        List<ReleaseRow> parsed = SentryApiClient.ParseReleaseRows(doc.RootElement, ["mobile-app"]);

        List<CurrentRelease> current = SentryMonitor.PickCurrentReleases(
            parsed,
            new Dictionary<string, System.DateTimeOffset>
            {
                ["app@4.12.1+1"] = now.AddDays(-5),
                ["Legacy@1.0.3+abc1234"] = now.AddDays(-400),
            },
            now);

        CurrentRelease only = Assert.Single(current);
        Assert.Equal("iOS 4.12.1", only.Label);
    }

    [Fact]
    public void An_app_whose_release_date_is_unknown_stays_current()
    {
        using JsonDocument doc = JsonDocument.Parse(Rows);

        List<CurrentRelease> current = SentryMonitor.PickCurrentReleases(
            SentryApiClient.ParseReleaseRows(doc.RootElement, ["mobile-app"]),
            new Dictionary<string, System.DateTimeOffset>(),
            new System.DateTimeOffset(2026, 12, 2, 10, 0, 0, System.TimeSpan.Zero));

        Assert.Equal(2, current.Count);
    }

    [Fact]
    public void Reach_on_a_release_is_what_the_search_filtered_to_rather_than_the_whole_issue()
    {
        const string page = """
            [
              { "id": "1", "project": { "slug": "mobile-app" }, "userCount": 500, "filtered": { "userCount": 3 } },
              { "id": "2", "project": { "slug": "mobile-app" }, "userCount": 9, "filtered": null },
              { "id": "3", "project": { "slug": "elsewhere" }, "userCount": 9, "filtered": { "userCount": 9 } }
            ]
            """;
        using JsonDocument doc = JsonDocument.Parse(page);

        Dictionary<string, int> users = SentryApiClient.ParseFilteredUsers(doc.RootElement, ["mobile-app"]);

        Assert.Equal(3, users["1"]);
        Assert.Equal(9, users["2"]);
        Assert.False(users.ContainsKey("3"));
    }

    [Fact]
    public void An_app_retired_on_one_platform_stays_current_on_another()
    {
        System.DateTimeOffset now = new(2026, 12, 2, 10, 0, 0, System.TimeSpan.Zero);
        const string rows = """
            {
              "data": [
                { "project": "mobile-app", "release": "app@4.12.1+1", "os.name": "iOS", "count_unique(user)": 500 },
                { "project": "mobile-app", "release": "app@3.0.0+300", "os.name": "Android", "count_unique(user)": 2 }
              ]
            }
            """;
        using JsonDocument doc = JsonDocument.Parse(rows);

        List<CurrentRelease> current = SentryMonitor.PickCurrentReleases(
            SentryApiClient.ParseReleaseRows(doc.RootElement, ["mobile-app"]),
            new Dictionary<string, System.DateTimeOffset>
            {
                ["app@4.12.1+1"] = now.AddDays(-5),
                ["app@3.0.0+300"] = now.AddDays(-200),
            },
            now);

        Assert.Equal("iOS", Assert.Single(current).Platform);
    }
}
