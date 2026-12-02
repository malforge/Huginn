using System;
using System.Collections.Generic;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

/// <summary>Who a failing route fails for: which app versions and platforms, and whether the caller gave up.</summary>
public sealed class RouteAudienceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static readonly AppInsightsComponent Component = new() { Name = "prod-insights", AppId = "app" };

    private static readonly string[] Columns =
    [
        "name", "total", "recorded", "failed", "notFound", "p95", "codes", "users", "lastFailed",
        "firstFailed", "gaveUp", "versioned", "onCurrent", "platforms", "versionsKnown",
    ];

    private static ServiceFinding Route(
        long failed = 400, long gaveUp = 0, long versioned = 0, long onCurrent = 0, string platforms = "iOS, Android",
        string firstFailed = "2026-12-02T01:00:00Z", bool versionsKnown = true)
    {
        QueryTable table = new(Columns,
        [
            ["GET /api/v2/payment/count", "400", "40", failed.ToString(), "400", "120", "404", "116",
             "2026-12-02T11:00:00Z", firstFailed, gaveUp.ToString(), versioned.ToString(), onCurrent.ToString(), platforms,
             versionsKnown ? "true" : "false"],
        ]);
        return Assert.Single(AppInsightsMonitor.FromRoutes(
            table, Component, 1440, new AppSettings(new NoCredentials()), [], Now));
    }

    [Fact]
    public void A_route_failing_only_for_older_app_versions_is_old_installs()
    {
        ServiceFinding finding = Route(versioned: 400, onCurrent: 0);

        Assert.True(finding.IsOldInstallsOnly);
        Assert.Equal("old app versions only · iOS, Android", finding.Audience);
    }

    [Fact]
    public void A_route_failing_for_the_current_app_versions_says_how_many_calls()
    {
        ServiceFinding finding = Route(versioned: 400, onCurrent: 120);

        Assert.False(finding.IsOldInstallsOnly);
        Assert.Equal("120 failed on current app versions · iOS, Android", finding.Audience);
    }

    [Fact]
    public void Without_a_recorded_app_version_the_audience_is_unknown_rather_than_old()
    {
        ServiceFinding finding = Route(versioned: 0);

        Assert.False(finding.IsOldInstallsOnly);
        Assert.Equal("app version unknown · iOS, Android", finding.Audience);
    }

    [Fact]
    public void A_route_whose_every_failure_is_the_caller_giving_up_is_not_a_server_fault()
    {
        ServiceFinding finding = Route(failed: 400, gaveUp: 400);

        Assert.True(finding.IsCallerGaveUp);
        Assert.Equal("every failure is the caller giving up · iOS, Android", finding.Audience);
    }

    [Fact]
    public void A_finding_knows_when_its_first_failure_in_the_window_was()
    {
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero), Route().FirstFailed);
    }

    [Fact]
    public void Without_known_current_versions_nothing_is_called_old()
    {
        ServiceFinding finding = Route(versioned: 400, onCurrent: 0, versionsKnown: false);

        Assert.False(finding.IsOldInstallsOnly);
        Assert.Equal("current app versions unknown · iOS, Android", finding.Audience);
    }

    [Fact]
    public void A_few_old_versions_among_mostly_unversioned_failures_is_not_old_installs_only()
    {
        ServiceFinding finding = Route(failed: 400, versioned: 3, onCurrent: 0);

        Assert.False(finding.IsOldInstallsOnly);
        Assert.Equal("3 from old app versions, the rest unknown · iOS, Android", finding.Audience);
    }

    [Fact]
    public void A_route_from_a_query_without_these_columns_still_reads_as_before()
    {
        QueryTable table = new(
            ["name", "total", "recorded", "failed", "notFound", "p95", "codes", "users", "lastFailed"],
            [["GET /x", "400", "40", "400", "0", "120", "500", "3", "2026-12-02T11:00:00Z"]]);

        ServiceFinding finding = Assert.Single(AppInsightsMonitor.FromRoutes(
            table, Component, 1440, new AppSettings(new NoCredentials()), [], Now));

        Assert.False(finding.IsOldInstallsOnly);
        Assert.False(finding.IsCallerGaveUp);
        Assert.Null(finding.FirstFailed);
        Assert.Equal("", finding.Audience);
    }
}
