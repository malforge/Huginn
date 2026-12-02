using System.Collections.Generic;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class HealthJudgeTests
{
    private static readonly System.DateTimeOffset Built = new(2026, 11, 27, 9, 0, 0, System.TimeSpan.Zero);

    private static readonly CurrentRelease Ios =
        new("mobile-app", "app", "iOS", "app@4.12.1+1", "4.12.1", 500, Previous: "app@4.11.2+1", Created: Built);

    /// <summary>20,000 people on the release today, 0.5% of them crashing.</summary>
    private static readonly ReleaseHealth Today = new(0.995, 20000);

    private static SentryIssueItem Crash(string code, int day, string assignee = "", bool muted = false) => new()
    {
        Id = code,
        ShortId = $"MOBILE-APP-{code}",
        ProjectSlug = "mobile-app",
        Title = "System.ArgumentException: element does not belong to this ScrollView",
        Level = "error",
        AssigneeId = assignee,
        AssigneeName = assignee,
        IsMuted = muted,
        IsReleaseJudged = true,
        NotesRead = true,
        CurrentReleaseUsers24h = day,
        CurrentReleaseUsers7d = day,
        ReachByRelease = new Dictionary<string, (int, int)> { [Ios.Key] = (day, day) },
    };

    private static ReleaseTile Judge(
        ReleaseHealth? toDate = null, ReleaseHealth? previous = null, params SentryIssueItem[] issues) =>
        HealthJudge.Judge(Ios, Today, toDate, previous, issues);

    [Fact]
    public void An_unowned_crash_reaching_a_tenth_of_a_percent_of_the_release_today_is_red()
    {
        ReleaseTile tile = Judge(issues: Crash("A12", day: 38));

        Assert.Equal(HealthLevel.Red, tile.Level);
        Assert.Equal("MOBILE-APP-A12", tile.Worst!.ShortId);
    }

    [Fact]
    public void A_crash_whose_notes_are_not_read_yet_is_amber_since_they_may_name_its_fix()
    {
        SentryIssueItem unread = Crash("A12", day: 38);
        unread.NotesRead = false;

        ReleaseTile tile = Judge(issues: unread);

        Assert.Equal(HealthLevel.Amber, tile.Level);
        Assert.Equal("notes not read yet", tile.WorstOwner);
    }

    [Fact]
    public void The_same_crash_with_someone_on_it_is_amber_so_red_keeps_meaning_nobody_is()
    {
        Assert.Equal(HealthLevel.Amber, Judge(issues: Crash("A12", day: 38, assignee: "Kari")).Level);
    }

    [Fact]
    public void A_muted_crash_is_known_about_and_so_amber_at_most()
    {
        Assert.Equal(HealthLevel.Amber, Judge(issues: Crash("A12", day: 38, muted: true)).Level);
    }

    [Fact]
    public void A_crash_below_the_share_that_matters_leaves_the_release_green()
    {
        Assert.Equal(HealthLevel.Green, Judge(issues: Crash("A0E", day: 9)).Level);
    }

    [Fact]
    public void A_warning_is_a_report_rather_than_a_crash_and_never_turns_a_release_red()
    {
        SentryIssueItem report = Crash("9ZN", day: 700);
        SentryIssueItem warning = new()
        {
            Id = report.Id, ShortId = report.ShortId, ProjectSlug = report.ProjectSlug, Title = "Transport stall",
            Level = "warning", IsReleaseJudged = true, CurrentReleaseUsers24h = 700, CurrentReleaseUsers7d = 700,
            ReachByRelease = report.ReachByRelease,
        };

        Assert.Equal(HealthLevel.Green, Judge(issues: warning).Level);
    }

    [Fact]
    public void A_crash_free_rate_well_below_the_previous_release_at_the_same_age_is_red()
    {
        ReleaseTile tile = Judge(toDate: new(0.990, 30000), previous: new(0.996, 28000));

        Assert.Equal(HealthLevel.Red, tile.Level);
    }

    [Fact]
    public void A_crash_free_rate_a_little_below_the_previous_release_is_amber()
    {
        Assert.Equal(HealthLevel.Amber, Judge(toDate: new(0.993, 30000), previous: new(0.996, 28000)).Level);
    }

    [Fact]
    public void A_crash_free_rate_without_a_baseline_judges_nothing()
    {
        Assert.Equal(HealthLevel.Green, Judge(toDate: new(0.90, 30000)).Level);
    }

    [Fact]
    public void A_tile_reads_in_one_line_with_rate_change_daily_crashes_and_the_worst_crash()
    {
        ReleaseTile tile = Judge(toDate: new(0.994, 30000), previous: new(0.996, 28000), Crash("A12", day: 38));

        Assert.Equal(
            "iOS 4.12.1 · 99.4% (↓0.2) · 100 crashing/day · worst: A12 ArgumentException, 38 users today, unowned",
            tile.Line);
    }

    [Theory]
    [InlineData("System.ArgumentException: element does not belong to this ScrollView", "ArgumentException")]
    [InlineData("ApplicationNotResponding: Background ANR", "ApplicationNotResponding")]
    [InlineData("xamarin_UIApplicationMain", "xamarin_UIApplicationMain")]
    [InlineData("Request to api.example.com timed out", "Request to api.example.com timed out")]
    [InlineData("Could not load 'Foo, Version=1.0.0.0' because the assembly was not found anywhere", "Could not load 'Foo, Version=1.0.0.0' because…")]
    public void A_crash_reads_as_its_exception_type_on_the_strip(string title, string shortTitle)
    {
        Assert.Equal(shortTitle, HealthJudge.ShortTitle(title));
    }

    [Fact]
    public void A_tile_without_sessions_says_so_rather_than_showing_a_rate()
    {
        ReleaseTile tile = HealthJudge.Judge(Ios, null, null, null, []);

        Assert.Equal("iOS 4.12.1 · no sessions", tile.Line);
        Assert.Equal(HealthLevel.Green, tile.Level);
    }

    private static SentryIssueItem Fixed(FixState state, int day, System.DateTimeOffset? releasedAt = null, string assignee = "")
    {
        SentryIssueItem issue = Crash("A0V", day, assignee);
        issue.Reference = new WorkReference(4321, 1234);
        issue.FixState = state;
        issue.FixReleasedAt = releasedAt;
        return issue;
    }

    [Fact]
    public void A_crash_fixed_but_not_released_is_amber_and_says_where_the_fix_is()
    {
        ReleaseTile tile = Judge(issues: Fixed(FixState.FixedNotReleased, day: 30));

        Assert.Equal(HealthLevel.Amber, tile.Level);
        Assert.Equal("fixed in !4321, not released yet", tile.WorstOwner);
    }

    [Fact]
    public void A_fix_released_yet_still_crashing_on_the_current_release_is_red_because_it_did_not_fix_it()
    {
        ReleaseTile tile = Judge(issues: Fixed(FixState.Released, day: 30, releasedAt: Built.AddDays(-10)));

        Assert.Equal(HealthLevel.Red, tile.Level);
        Assert.Equal("released in !4321 but still on the current release", tile.WorstOwner);
    }

    [Fact]
    public void A_fix_released_still_crashing_is_red_whoever_it_is_still_assigned_to()
    {
        ReleaseTile tile = Judge(issues: Fixed(FixState.Released, day: 30, releasedAt: Built.AddDays(-10), assignee: "Kari"));

        Assert.Equal(HealthLevel.Red, tile.Level);
    }

    [Fact]
    public void A_fix_that_reached_the_released_branch_after_this_build_is_waiting_for_the_next_one()
    {
        ReleaseTile tile = Judge(issues: Fixed(FixState.Released, day: 30, releasedAt: Built.AddDays(2)));

        Assert.Equal(HealthLevel.Amber, tile.Level);
        Assert.Equal("released in !4321 after this build", tile.WorstOwner);
    }

    [Fact]
    public void Sessions_shared_with_another_platform_are_shown_as_such_and_judge_nothing()
    {
        CurrentRelease android = Ios with { Platform = "Android" };

        ReleaseTile tile = HealthJudge.Judge(Ios, Today, new(0.990, 30000), new(0.996, 28000), [], [android]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("99.0% (↓0.6) with Android", tile.Line);
    }

    [Fact]
    public void A_fix_released_only_days_before_the_release_was_made_may_still_be_missing_from_its_build()
    {
        ReleaseTile tile = Judge(issues: Fixed(FixState.Released, day: 30, releasedAt: Built.AddDays(-3)));

        Assert.Equal(HealthLevel.Amber, tile.Level);
    }

    [Fact]
    public void A_rate_drop_on_too_few_sessions_is_noise_and_judges_nothing()
    {
        Assert.Equal(HealthLevel.Green, Judge(toDate: new(0.96, 30), previous: new(0.996, 28000)).Level);
    }

    [Fact]
    public void A_worst_crash_nobody_hit_today_says_this_week_rather_than_zero_today()
    {
        SentryIssueItem quiet = Crash("A0E", day: 0);
        quiet.ReachByRelease = new Dictionary<string, (int, int)> { [Ios.Key] = (0, 7) };

        ReleaseTile tile = Judge(issues: quiet);

        Assert.Contains("7 users this week", tile.Line);
        Assert.DoesNotContain("0 users today", tile.Line);
    }
}
