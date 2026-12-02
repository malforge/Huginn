using System.Collections.Generic;
using System.Linq;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class CurrentReleaseLensTests
{
    private static readonly CurrentRelease Ios = new("mobile-app", "app", "iOS", "app@4.12.1+1", "4.12.1", 40);
    private static readonly CurrentRelease Android = new("mobile-app", "app", "Android", "app@4.12.0+412000", "4.12.0", 300);

    private static SentryIssueItem Issue(string id, string project = "mobile-app") =>
        new() { Id = id, ShortId = $"MOBILE-APP-{id}", ProjectSlug = project };

    private static readonly Dictionary<string, ReleaseReach> Reach = new()
    {
        [Ios.Key] = new(new() { ["1"] = 12 }, new() { ["1"] = 36, ["2"] = 3 }),
        [Android.Key] = new(new() { ["1"] = 4 }, new() { ["1"] = 9 }),
    };

    [Fact]
    public void An_issue_on_the_current_releases_counts_its_people_there_across_platforms()
    {
        SentryIssueItem issue = Issue("1");

        SentryMonitor.ApplyCurrentReleases([issue], [Ios, Android], Reach);

        Assert.True(issue.IsOnCurrentRelease);
        Assert.Equal(16, issue.CurrentReleaseUsers24h);
        Assert.Equal(45, issue.CurrentReleaseUsers7d);
        Assert.Equal("iOS 4.12.1, Android 4.12.0", issue.CurrentReleasesHit);
    }

    [Fact]
    public void Two_platforms_shipping_under_one_release_name_are_counted_apart()
    {
        CurrentRelease ios = new("mobile-app", "app", "iOS", "app@4.12.1+1", "4.12.1", 40);
        CurrentRelease android = new("mobile-app", "app", "Android", "app@4.12.1+1", "4.12.1", 30);
        SentryIssueItem issue = Issue("1");

        SentryMonitor.ApplyCurrentReleases([issue], [ios, android], new Dictionary<string, ReleaseReach>
        {
            [ios.Key] = new(new() { ["1"] = 5 }, new() { ["1"] = 7 }),
            [android.Key] = new(new() { ["1"] = 0 }, new() { ["1"] = 0 }),
        });

        Assert.Equal(5, issue.CurrentReleaseUsers24h);
        Assert.Equal("iOS 4.12.1", issue.CurrentReleasesHit);
    }

    [Fact]
    public void An_issue_seen_this_week_but_not_today_is_still_on_the_current_release()
    {
        SentryIssueItem issue = Issue("2");

        SentryMonitor.ApplyCurrentReleases([issue], [Ios, Android], Reach);

        Assert.True(issue.IsOnCurrentRelease);
        Assert.Equal(0, issue.CurrentReleaseUsers24h);
        Assert.Equal("iOS 4.12.1", issue.CurrentReleasesHit);
    }

    [Fact]
    public void An_issue_absent_from_every_current_release_is_old_installs_only()
    {
        SentryIssueItem issue = Issue("3");

        SentryMonitor.ApplyCurrentReleases([issue], [Ios, Android], Reach);

        Assert.True(issue.IsReleaseJudged);
        Assert.False(issue.IsOnCurrentRelease);
    }

    [Fact]
    public void An_issue_seen_after_the_reach_was_read_is_unknown_rather_than_old()
    {
        System.DateTimeOffset read = new(2026, 12, 2, 10, 0, 0, System.TimeSpan.Zero);
        SentryIssueItem issue = new() { Id = "new", ShortId = "MOBILE-APP-NEW", ProjectSlug = "mobile-app", LastSeen = read.AddMinutes(5) };

        SentryMonitor.ApplyCurrentReleases([issue], [Ios, Android], Reach, read);

        Assert.False(issue.IsReleaseJudged);
        Assert.False(issue.IsOldInstallsOnly);
    }

    [Fact]
    public void An_issue_in_a_project_without_a_known_current_release_is_not_judged()
    {
        SentryIssueItem issue = Issue("1", project: "backend");

        SentryMonitor.ApplyCurrentReleases([issue], [Ios, Android], Reach);

        Assert.False(issue.IsReleaseJudged);
        Assert.False(issue.IsOnCurrentRelease);
    }

    [Fact]
    public void A_current_release_whose_counts_could_not_be_read_leaves_its_project_unjudged()
    {
        SentryIssueItem issue = Issue("3");

        SentryMonitor.ApplyCurrentReleases([issue], [Ios, Android], new Dictionary<string, ReleaseReach> { [Ios.Key] = Reach[Ios.Key] });

        Assert.False(issue.IsReleaseJudged);
    }

    private static SentryIssueItem Ranked(string id, int recent, int day, int week, bool judged = true) =>
        new()
        {
            Id = id, ProjectSlug = "mobile-app", RecentUserCount = recent,
            IsReleaseJudged = judged, CurrentReleaseUsers24h = day, CurrentReleaseUsers7d = week,
        };

    [Fact]
    public void Now_ranks_by_people_on_the_current_release_today_then_this_week()
    {
        SentryIssueItem[] issues =
        [
            Ranked("week", recent: 300, day: 1, week: 90),
            Ranked("today", recent: 40, day: 38, week: 38),
            Ranked("steady", recent: 300, day: 1, week: 20),
        ];

        Assert.Equal(["today", "week", "steady"], SentryMonitor.Ranked(issues, allTime: false).Select(i => i.Id));
    }

    [Fact]
    public void Without_a_release_lens_now_ranks_by_the_last_fortnight_as_before()
    {
        SentryIssueItem[] issues =
        [
            Ranked("small", recent: 5, day: 0, week: 0, judged: false),
            Ranked("big", recent: 50, day: 0, week: 0, judged: false),
        ];

        Assert.Equal(["big", "small"], SentryMonitor.Ranked(issues, allTime: false).Select(i => i.Id));
    }

    [Fact]
    public void A_big_issue_in_a_project_without_a_lens_is_not_sunk_below_a_tiny_judged_one()
    {
        SentryIssueItem[] issues =
        [
            Ranked("tiny", recent: 1, day: 1, week: 1),
            Ranked("big", recent: 2000, day: 0, week: 0, judged: false),
        ];

        Assert.Equal(["big", "tiny"], SentryMonitor.Ranked(issues, allTime: false).Select(i => i.Id));
    }

    [Fact]
    public void An_issue_judged_and_absent_from_every_current_release_is_old_installs_only()
    {
        Assert.True(Ranked("old", recent: 900, day: 0, week: 0).IsOldInstallsOnly);
        Assert.False(Ranked("unknown", recent: 900, day: 0, week: 0, judged: false).IsOldInstallsOnly);
    }
}
