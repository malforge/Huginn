using System;
using System.Collections.Generic;
using System.Text.Json;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class ActiveUsersTests
{
    /// <summary>Sessions grouped by project with a daily series, the last bucket being today so far.</summary>
    private const string Sessions = """
        {
          "intervals": ["2026-11-29T00:00:00Z", "2026-11-30T00:00:00Z", "2026-12-01T00:00:00Z", "2026-12-02T00:00:00Z"],
          "groups": [
            { "by": { "project": 1 }, "totals": { "count_unique(user)": 900 },
              "series": { "count_unique(user)": [300, 120, 310, 140], "crash_free_rate(user)": [0.99, 1.0, 0.98, null] } },
            { "by": { "project": 2 }, "totals": { "count_unique(user)": 10 },
              "series": { "count_unique(user)": [3, 1, 4, 2], "crash_free_rate(user)": [1.0, 1.0, 0.5, null] } }
          ]
        }
        """;

    private static ActiveUsersSeries Parse()
    {
        using JsonDocument doc = JsonDocument.Parse(Sessions);
        return SentryApiClient.ParseActiveUsers(doc.RootElement);
    }

    [Fact]
    public void Projects_are_separate_apps_so_their_people_add_up()
    {
        Assert.Equal(910, Parse().Total);
    }

    [Fact]
    public void The_daily_series_leaves_out_today_which_is_not_over_yet()
    {
        ActiveUsersSeries series = Parse();

        Assert.Equal([303, 121, 314], series.Daily);
        Assert.Equal(new DateOnly(2026, 11, 29), series.FirstDay);
    }

    [Fact]
    public void The_daily_crash_free_share_weighs_each_app_by_its_people()
    {
        ActiveUsersSeries series = Parse();

        Assert.Equal((0.99 * 300 + 1.0 * 3) / 303, series.CrashFreeDaily![0]!.Value, 6);
        Assert.Equal((0.98 * 310 + 0.5 * 4) / 314, series.CrashFreeDaily[2]!.Value, 6);
    }

    [Fact]
    public void The_servers_own_count_is_read_as_exact_logins_by_window_and_by_day()
    {
        QueryTable latest = new(["window", "timestamp", "value"],
        [
            ["1d", "2026-12-02T06:00:00Z", "28120"],
            ["7d", "2026-12-02T06:00:00Z", "63010"],
            ["30d", "2026-12-02T06:00:00Z", "88412"],
        ]);
        // By the day each value was emitted. The job runs early in the day, so its 1d value
        // is the day before: the 28120 emitted this morning is yesterday's.
        QueryTable perDay = new(["day", "users"],
        [
            ["2026-12-01T00:00:00Z", "13200"],
            ["2026-12-02T00:00:00Z", "28120"],
        ]);

        ActiveUsers people = AppInsightsMonitor.FromMetric("server", latest, perDay, new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero))!;

        Assert.True(people.Exact);
        Assert.Equal("logged in", people.Counts);
        Assert.Equal(88412, people.Last30d);
        Assert.Equal([13200, 28120], people.Daily);
        Assert.Equal((88412, 3), people.Reach);
        Assert.Equal(new DateOnly(2026, 11, 30), people.FirstDay);
    }

    [Fact]
    public void Before_todays_run_the_count_ends_the_day_before_yesterday_rather_than_on_a_gap()
    {
        QueryTable latest = new(["window", "timestamp", "value"], [["1d", "2026-12-01T03:05:00Z", "13200"]]);
        QueryTable perDay = new(["day", "users"], [["2026-12-01T00:00:00Z", "13200"]]);

        ActiveUsers people = AppInsightsMonitor.FromMetric("server", latest, perDay, new DateTimeOffset(2026, 12, 2, 2, 0, 0, TimeSpan.Zero))!;

        Assert.Equal([13200], people.Daily);
        Assert.Equal(new DateOnly(2026, 11, 30), people.FirstDay);
    }

    [Fact]
    public void Without_the_metric_lately_there_is_no_exact_count()
    {
        Assert.Null(AppInsightsMonitor.FromMetric("server", new(["window", "value"], []), new(["day", "users"], []), DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_day_without_a_reading_is_a_gap_rather_than_sliding_earlier_days_along()
    {
        QueryTable days = new(["day", "users"],
        [
            ["2026-11-28T00:00:00Z", "100"],
            ["2026-11-30T00:00:00Z", "300"],
        ]);

        (List<int?> daily, DateOnly first) = AppInsightsMonitor.ByDay(days, new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(new DateOnly(2026, 11, 28), first);
        Assert.Equal([100, null, 300, null], daily);
    }

    [Fact]
    public void A_device_count_has_no_reach_since_its_long_spans_are_not_people()
    {
        ActiveUsers devices = new("Sentry", "devices", 38244, 78088, 151955, [30000, 13000], new DateOnly(2026, 11, 30), 223207,
            CountsPeopleOverTime: false);

        Assert.Null(devices.Reach);
    }
}
