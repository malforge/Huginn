using System;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class ReadyToMergeTests
{
    private const string Head = "93228000c89aa1b2c3d4e5f60718293a4b5c6d7e";

    private static PullRequestItem Pr(int id = 57667, string head = Head, bool draft = false,
        PipelineState gates = PipelineState.Succeeded, string merge = "succeeded") => new()
    {
        PullRequestId = id,
        Title = "Count the people who log in",
        HeadCommit = head,
        MergeStatus = merge,
        IsDraft = draft,
        PipelineStatus = gates,
        CreationDate = DateTime.UtcNow,
    };

    private static ReadyMark Mark(string head = "93228000c89", int id = 57667) => new()
    {
        PullRequestId = id, Head = head, Agent = "Lily (agent-2)", Note = "fallback review in place of CodeRabbit",
    };

    [Fact]
    public void A_mark_on_the_current_head_holds()
    {
        Assert.Null(ReadyToMerge.Refusal(Pr(), Mark()));
        Assert.Null(ReadyToMerge.Refusal(Pr(), Mark(Head.ToUpperInvariant())));
    }

    [Fact]
    public void A_push_after_the_mark_drops_it()
    {
        string? why = ReadyToMerge.Refusal(Pr(head: "aa11bb22cc33dd44ee55ff6600112233aabbccdd"), Mark());

        Assert.Equal("its head is now aa11bb2, not the 9322800 that was checked", why);
    }

    [Fact]
    public void Too_short_a_head_proves_nothing()
    {
        Assert.Equal("the head given, 932, is shorter than 7 characters", ReadyToMerge.Refusal(Pr(), Mark("932")));
    }

    [Theory]
    [InlineData(true, PipelineState.Succeeded, "succeeded", "it is a draft")]
    [InlineData(false, PipelineState.Failed, "succeeded", "a gate failed")]
    [InlineData(false, PipelineState.Succeeded, "conflicts", "it has merge conflicts")]
    public void What_Huginn_sees_going_wrong_drops_it(bool draft, PipelineState gates, string merge, string why)
    {
        Assert.Equal(why, ReadyToMerge.Refusal(Pr(draft: draft, gates: gates, merge: merge), Mark()));
    }

    [Fact]
    public void Gates_still_running_do_not_drop_it()
    {
        // A required build that expires is queued again without anything having changed.
        Assert.Null(ReadyToMerge.Refusal(Pr(gates: PipelineState.Running), Mark()));
    }

    [Fact]
    public void Each_pull_request_gets_its_mark_while_it_holds_and_the_reason_once_it_does_not()
    {
        PullRequestItem held = Pr(1), moved = Pr(2, head: "aa11bb22cc33"), unmarked = Pr(3);

        ReadyToMerge.Apply([held, moved, unmarked], [Mark(id: 1), Mark(id: 2)]);

        Assert.Equal("Lily (agent-2)", held.ReadyMark?.Agent);
        Assert.Null(held.ReadyDropped);
        Assert.Null(moved.ReadyMark);
        Assert.StartsWith("its head is now aa11bb2", moved.ReadyDropped);
        Assert.Null(unmarked.ReadyMark);
        Assert.Null(unmarked.ReadyDropped);
    }

    [Fact]
    public void A_ready_pull_request_comes_first_and_counts_in_the_badge()
    {
        PullRequestItem ready = Pr(1);
        ready.ReadyMark = Mark(id: 1);
        PullRequestItem other = Pr(2);

        CategorizedPrs cats = PrCategorizationService.Categorize(new PollResult
        {
            ReviewPrs = [],
            UnstaffedPrs = [],
            StaffedMyPrs = [ready, other],
            UserId = "me",
        }, showApproved: false);

        Assert.Equal([ready], cats.ReadyToMerge);
        Assert.Equal([other], cats.AutoCompleteOff);
        Assert.Equal(2, cats.BadgeCount);
    }
}
