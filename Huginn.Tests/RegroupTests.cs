using System;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class RegroupTests
{
    private static SentryIssueItem Issue(string code, DateTimeOffset firstSeen, string title = "System.ArgumentException: element does not belong to this ScrollView", string culprit = "Go.Components.ScrollView") => new()
    {
        Id = code,
        ShortId = $"MOBILE-APP-{code}",
        ProjectSlug = "mobile-app",
        Title = title,
        Culprit = culprit,
        FirstSeen = firstSeen,
    };

    private static readonly DateTimeOffset Nov19 = new(2026, 11, 19, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Dec1 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_newer_issue_with_the_same_title_points_at_the_older_one()
    {
        SentryIssueItem older = Issue("A07", Nov19);
        older.Reference = new WorkReference(4317, null);
        older.FixState = FixState.FixedNotReleased;
        SentryIssueItem newer = Issue("A12", Dec1);

        SentryMonitor.LinkRegroupings([newer, older]);

        Assert.Same(older, newer.SameAs);
        Assert.Null(older.SameAs);
        Assert.Equal("same crash as A07? fixed in !4317, not released yet", newer.SameAsLine);
    }

    [Fact]
    public void A_moved_culprit_is_still_the_same_crash_since_a_regrouping_moves_it_too()
    {
        SentryIssueItem older = Issue("A07", Nov19);
        older.FixState = FixState.InProgress;
        SentryIssueItem newer = Issue("A12", Dec1, culprit: "Go.Features.Other");

        SentryMonitor.LinkRegroupings([newer, older]);

        Assert.Same(older, newer.SameAs);
    }

    [Fact]
    public void A_different_title_is_a_different_crash()
    {
        SentryIssueItem older = Issue("A07", Nov19);
        SentryIssueItem newer = Issue("A12", Dec1, title: "System.NullReferenceException");

        SentryMonitor.LinkRegroupings([newer, older]);

        Assert.Null(newer.SameAs);
    }

    [Fact]
    public void With_nobody_on_any_older_one_nothing_is_named()
    {
        SentryIssueItem oldest = Issue("A07", Nov19);
        SentryIssueItem middle = Issue("A0Z", Nov19.AddDays(5));
        SentryIssueItem newest = Issue("A12", Dec1);

        SentryMonitor.LinkRegroupings([newest, middle, oldest]);

        Assert.Null(middle.SameAs);
        Assert.Null(newest.SameAs);
    }

    [Fact]
    public void An_older_one_someone_is_on_is_named_over_a_nearer_one_nobody_is()
    {
        SentryIssueItem owned = Issue("A07", Nov19);
        owned.FixState = FixState.FixedNotReleased;
        SentryIssueItem nearer = Issue("A0Z", Nov19.AddDays(5));
        SentryIssueItem newest = Issue("A12", Dec1);

        SentryMonitor.LinkRegroupings([newest, nearer, owned]);

        Assert.Same(owned, newest.SameAs);
    }

    [Fact]
    public void An_older_issue_someone_is_assigned_without_notes_is_named_without_a_fix()
    {
        SentryIssueItem older = Issue("A07", Nov19);
        older.FixState = FixState.InProgress;
        SentryIssueItem newer = Issue("A12", Dec1);

        SentryMonitor.LinkRegroupings([newer, older]);

        Assert.Equal("same crash as A07? in progress", newer.SameAsLine);
    }
}
