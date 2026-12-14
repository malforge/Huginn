using System;
using Huginn.Models;
using Xunit;

namespace Huginn.Tests;

public sealed class SentryIssueItemTests
{
    [Fact]
    public void Reach_says_everyone_reached_and_since_when()
    {
        SentryIssueItem issue = new()
        {
            UserCount = 1353,
            FirstSeen = new DateTimeOffset(2024, 4, 14, 12, 0, 0, TimeSpan.Zero),
        };

        Assert.Equal("1,353 users since Apr 14, 2024", issue.Reach);
    }

    [Fact]
    public void Recent_reach_names_its_window()
    {
        SentryIssueItem issue = new() { RecentUserCount = 40 };

        Assert.Equal("40 in 14d", issue.RecentReach);
    }

    [Fact]
    public void The_subtitle_carries_both_reaches()
    {
        SentryIssueItem issue = new()
        {
            ShortId = "MOBILE-APP-4T7",
            ProjectSlug = "mobile-app",
            UserCount = 1,
            RecentUserCount = 1,
            FirstSeen = new DateTimeOffset(2024, 4, 14, 12, 0, 0, TimeSpan.Zero),
        };

        Assert.Equal("4T7 · 1 user since Apr 14, 2024 · 1 in 14d", issue.Subtitle);
    }

    [Fact]
    public void A_crash_set_aside_says_who_has_it_and_when_it_comes_back()
    {
        SentryIssueItem issue = new() { AssigneeId = "7", AssigneeName = "Kari Nordmann" };

        Assert.Equal("assigned to Kari Nordmann · back if its 14-day reach doubles or it regresses", issue.AssignedLine);
    }

    [Fact]
    public void A_crash_assigned_to_a_team_names_the_team()
    {
        SentryIssueItem issue = new() { AssigneeId = "3", AssigneeName = "mobile", AssigneeIsTeam = true };

        Assert.Equal("assigned to team mobile · back if its 14-day reach doubles or it regresses", issue.AssignedLine);
    }

    private static readonly DateTimeOffset Built = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static SentryIssueItem Released(DateTimeOffset fixReleasedAt) => new()
    {
        AssigneeId = "7",
        AssigneeName = "Kari Nordmann",
        FixState = FixState.Released,
        Reference = new WorkReference(54304, null),
        FixReleasedAt = fixReleasedAt,
        NewestBuildMadeAt = Built,
        CurrentReleaseUsers7d = 551,
    };

    [Fact]
    public void An_assigned_crash_whose_released_fix_did_not_fix_it_is_not_set_aside()
    {
        SentryIssueItem issue = Released(Built.AddDays(-30));

        Assert.False(issue.IsSetAside);
        Assert.Equal("assigned to Kari Nordmann", issue.AssignedLine);
        Assert.Equal("released in !54304 but still on the current release", issue.FixLine);
    }

    [Fact]
    public void An_assigned_crash_whose_fix_may_postdate_the_build_stays_set_aside()
    {
        SentryIssueItem issue = Released(Built.AddDays(-2));

        Assert.True(issue.IsSetAside);
        Assert.Equal("released in !54304 after the current build", issue.FixLine);
    }

    [Theory]
    [InlineData("fatal", true)]
    [InlineData("error", true)]
    [InlineData("warning", false)]
    [InlineData("info", false)]
    public void Only_fatal_and_error_count_as_crashes(string level, bool crash)
    {
        Assert.Equal(crash, new SentryIssueItem { Level = level }.IsCrash);
    }
}
