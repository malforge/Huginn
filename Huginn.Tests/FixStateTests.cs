using System.Text.Json;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class FixStateTests
{
    /// <summary>An issue detail's activity, newest first, as Sentry returns it.</summary>
    private const string Detail = """
        {
          "activity": [
            { "type": "set_regression", "data": {} },
            { "type": "note", "data": { "text": "Being fixed in #1234, PR !4321." } },
            { "type": "note", "data": { "text": "Older guess: maybe !4000" } }
          ]
        }
        """;

    private static WorkReference Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return SentryApiClient.ParseWorkReference(doc.RootElement);
    }

    [Fact]
    public void The_newest_note_naming_a_pull_request_says_which_one_has_the_fix()
    {
        WorkReference reference = Parse(Detail);

        Assert.Equal(4321, reference.PullRequestId);
        Assert.Equal(1234, reference.WorkItemId);
    }

    [Fact]
    public void An_issue_without_notes_has_no_reference()
    {
        Assert.Equal(WorkReference.None, Parse("""{ "activity": [] }"""));
    }

    [Fact]
    public void A_work_item_alone_is_work_in_progress_without_a_fix()
    {
        WorkReference reference = Parse("""{ "activity": [ { "type": "note", "data": { "text": "See #4242" } } ] }""");

        Assert.Null(reference.PullRequestId);
        Assert.Equal(4242, reference.WorkItemId);
    }

    [Fact]
    public void Nobody_named_and_nothing_referenced_is_unowned()
    {
        Assert.Equal(FixState.Unowned, FixStates.Decide(WorkReference.None, assigned: false, pr: null));
    }

    [Fact]
    public void An_assignee_or_a_work_item_means_someone_is_on_it()
    {
        Assert.Equal(FixState.InProgress, FixStates.Decide(WorkReference.None, assigned: true, pr: null));
        Assert.Equal(FixState.InProgress, FixStates.Decide(new(null, 4242), assigned: false, pr: null));
    }

    [Fact]
    public void An_open_pull_request_is_in_progress()
    {
        Assert.Equal(FixState.InProgress,
            FixStates.Decide(new(4321, null), assigned: false, pr: new PullRequestFix(4321, "active", null)));
    }

    [Fact]
    public void A_merged_pull_request_not_yet_on_the_released_branch_is_fixed_not_released()
    {
        Assert.Equal(FixState.FixedNotReleased,
            FixStates.Decide(new(4321, null), assigned: false, pr: new PullRequestFix(4321, "completed", false)));
    }

    [Fact]
    public void A_merged_pull_request_on_the_released_branch_is_released()
    {
        Assert.Equal(FixState.Released,
            FixStates.Decide(new(4321, null), assigned: false, pr: new PullRequestFix(4321, "completed", true)));
    }

    [Fact]
    public void A_merged_pull_request_with_no_released_branch_to_check_is_fixed_not_released()
    {
        Assert.Equal(FixState.FixedNotReleased,
            FixStates.Decide(new(4321, null), assigned: false, pr: new PullRequestFix(4321, "completed", null)));
    }

    [Fact]
    public void An_abandoned_pull_request_leaves_nobody_on_it()
    {
        Assert.Equal(FixState.Unowned,
            FixStates.Decide(new(4321, null), assigned: false, pr: new PullRequestFix(4321, "abandoned", null)));
    }

    [Fact]
    public void A_released_fix_still_crashing_on_the_current_release_did_not_fix_it()
    {
        Assert.Equal("released in !4321 but still on the current release",
            FixStates.Line(FixState.Released, new(4321, null), onCurrentRelease: true));
        Assert.Equal("fixed in !4321, not released yet",
            FixStates.Line(FixState.FixedNotReleased, new(4321, null), onCurrentRelease: true));
    }

    [Fact]
    public void A_fix_released_after_the_build_it_crashes_on_is_waiting_for_the_next_build()
    {
        Assert.Equal("released in !4321 after the current build",
            FixStates.Line(FixState.Released, new(4321, null), onCurrentRelease: true, waitingForBuild: true));
    }

    [Fact]
    public void A_fix_waiting_on_a_weekly_cut_says_when_the_next_one_is()
    {
        System.DateOnly wednesday = new(2026, 12, 2);
        System.DateOnly? cut = FixStates.NextCut(System.DayOfWeek.Friday, wednesday);

        Assert.Equal(new System.DateOnly(2026, 12, 4), cut);
        Assert.Equal("fixed in !4321, not released yet · next cut Fri Dec 4",
            FixStates.Line(FixState.FixedNotReleased, new(4321, null), onCurrentRelease: true, cut));
    }

    [Fact]
    public void A_cut_day_that_is_today_is_today()
    {
        System.DateOnly friday = new(2026, 12, 4);

        Assert.Equal(friday, FixStates.NextCut(System.DayOfWeek.Friday, friday));
        Assert.Null(FixStates.NextCut(null, friday));
    }
}
