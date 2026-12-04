using System.Text.Json;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

/// <summary>Build policy evaluations as Azure DevOps returns them, read into the gates a pull request card shows.</summary>
public sealed class PolicyGatesTests
{
    private static string Eval(string type, string name, string status, string context) => 
        $"{{\"status\":\"{status}\",\"configuration\":{{\"type\":{{\"displayName\":\"{type}\"}},\"settings\":{{\"displayName\":\"{name}\"}}}},\"context\":{context}}}";

    private static (System.Collections.Generic.List<PipelineCheck> Checks, PipelineState State) Read(params string[] evals)
    {
        using JsonDocument doc = JsonDocument.Parse($$"""{"value":[{{string.Join(",", evals)}}]}""");
        var (checks, state, _) = PolicyGates.Read(doc.RootElement);
        return (checks, state);
    }

    private const string Running = """{"buildId":221329,"isExpired":false,"buildIsNotCurrent":false}""";
    private const string Expired = """{"buildId":220967,"isExpired":true,"buildIsNotCurrent":true}""";
    private const string NeverRun = """{"buildId":0,"isExpired":false,"buildIsNotCurrent":false}""";

    [Fact]
    public void An_expired_build_is_stalled_rather_than_running()
    {
        var (checks, state) = Read(Eval("Build", "ServerCore Gate", "queued", Expired), Eval("Build", "Client Gate", "approved", Running));

        Assert.Equal(PipelineState.Stalled, state);
        Assert.Equal("expired", checks[0].State);
    }

    [Fact]
    public void A_build_never_started_is_stalled_rather_than_running()
    {
        var (checks, state) = Read(Eval("Build", "Mobile Server Gate", "queued", NeverRun), Eval("Build", "ServerCore Gate", "queued", NeverRun));

        Assert.Equal(PipelineState.Stalled, state);
        Assert.Equal(["not-started", "not-started"], checks.ConvertAll(c => c.State));
    }

    [Fact]
    public void A_stalled_gate_outranks_one_still_running_but_not_one_that_failed()
    {
        Assert.Equal(PipelineState.Stalled, Read(Eval("Build", "a", "running", Running), Eval("Build", "b", "queued", Expired)).State);
        Assert.Equal(PipelineState.Failed, Read(Eval("Build", "a", "rejected", Running), Eval("Build", "b", "queued", Expired)).State);
    }

    [Fact]
    public void A_build_queued_with_a_build_is_still_running()
    {
        Assert.Equal(PipelineState.Running, Read(Eval("Build", "a", "queued", Running)).State);
    }

    [Fact]
    public void A_vote_policy_is_not_a_gate()
    {
        var (checks, state) = Read(
            Eval("Minimum number of reviewers", "", "queued", """{"evaluatedSourceCommit":"eeec0a5"}"""),
            Eval("Build", "a", "approved", Running));

        Assert.Single(checks);
        Assert.Equal(PipelineState.Succeeded, state);
    }

    [Fact]
    public void A_stalled_card_says_what_to_queue()
    {
        PullRequestItem pr = new()
        {
            PipelineStatus = PipelineState.Stalled,
            Checks = [new() { State = "expired" }, new() { State = "expired" }, new() { State = "not-started" }, new() { State = "approved" }],
        };

        Assert.Equal("2 gates expired, 1 not started", pr.PipelineLabel);
        Assert.Equal("1 gate expired", new PullRequestItem { PipelineStatus = PipelineState.Stalled, Checks = [new() { State = "expired" }] }.PipelineLabel);
    }

    [Fact]
    public void A_stalled_pull_request_is_listed_with_the_failed_ones()
    {
        PullRequestItem stalled = new() { PullRequestId = 1, PipelineStatus = PipelineState.Stalled, IsAutoCompleteSet = true };

        CategorizedPrs cats = PrCategorizationService.Categorize(new PollResult
        {
            ReviewPrs = [], UnstaffedPrs = [], StaffedMyPrs = [stalled], UserId = "me",
        }, showApproved: false);

        Assert.Equal([stalled], cats.FailedValidation);
    }

    [Fact]
    public void A_merge_conflict_is_the_problem_named_even_when_the_gates_also_stalled()
    {
        PullRequestItem conflicted = new()
        {
            PullRequestId = 57084, MergeStatus = "conflicts", PipelineStatus = PipelineState.Stalled,
            Checks = [new() { State = "not-started" }, new() { State = "not-started" }], IsAutoCompleteSet = true,
        };

        CategorizedPrs cats = PrCategorizationService.Categorize(new PollResult
        {
            ReviewPrs = [], UnstaffedPrs = [], StaffedMyPrs = [conflicted], UserId = "me",
        }, showApproved: false);

        Assert.Equal([conflicted], cats.FailedValidation);
        Assert.Equal("Merge conflict: its gates cannot run until it is resolved", conflicted.BlockedNote);
        Assert.Equal("Merge conflict", new PullRequestItem { MergeStatus = "conflicts", PipelineStatus = PipelineState.Succeeded }.BlockedNote);
        Assert.Equal("1 gate failed", new PullRequestItem { PipelineStatus = PipelineState.Failed, Checks = [new() { State = "rejected" }] }.BlockedNote);
    }
}
