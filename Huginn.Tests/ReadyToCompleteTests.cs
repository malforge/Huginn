using System;
using System.Text.Json;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

/// <summary>
/// Whether a pull request can be completed, read from Azure DevOps' own policy evaluations, with
/// the policies a team lets it still wait on.
/// </summary>
public sealed class ReadyToCompleteTests
{
    private static string Eval(string type, string status, bool blocking = true, string name = "") =>
        $"{{\"status\":\"{status}\",\"configuration\":{{\"isBlocking\":{(blocking ? "true" : "false")},"
        + $"\"type\":{{\"displayName\":\"{type}\"}},\"settings\":{{\"displayName\":\"{name}\"}}}},\"context\":{{\"buildId\":1}}}}";

    private static PullRequestItem Pr(string merge = "succeeded", bool draft = false, params string[] evals)
    {
        using JsonDocument doc = JsonDocument.Parse($"{{\"value\":[{string.Join(",", evals)}]}}");
        PullRequestItem pr = new() { PullRequestId = 1, MergeStatus = merge, IsDraft = draft, CreationDate = DateTime.UtcNow };
        (pr.Checks, pr.PipelineStatus, pr.Policies) = PolicyGates.Read(doc.RootElement);
        pr.PoliciesRead = true;
        return pr;
    }

    private static readonly string[] Votes = ["Minimum number of reviewers", "Required reviewers"];

    [Fact]
    public void By_default_every_blocking_policy_has_to_pass()
    {
        PullRequestItem pr = Pr(evals: [Eval("Minimum number of reviewers", "rejected"), Eval("Build", "approved", name: "CI")]);

        Assert.False(ReadyToComplete.Judge(pr, []).Ready);
    }

    [Fact]
    public void A_pull_request_whose_blocking_policies_all_passed_is_ready_whatever_the_others_say()
    {
        PullRequestItem pr = Pr(evals:
        [
            Eval("Minimum number of reviewers", "approved"), Eval("Comment requirements", "approved"),
            Eval("Build", "approved", name: "CI"), Eval("Work item linking", "rejected", blocking: false),
        ]);

        var (ready, waitingOn) = ReadyToComplete.Judge(pr, []);

        Assert.True(ready);
        Assert.Empty(waitingOn);
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("queued")]
    public void A_policy_the_team_lets_it_wait_on_does_not_keep_it_from_ready_however_it_reports(string status)
    {
        PullRequestItem pr = Pr(evals: [Eval("Minimum number of reviewers", status), Eval("Build", "approved", name: "CI")]);

        var (ready, waitingOn) = ReadyToComplete.Judge(pr, Votes);

        Assert.True(ready);
        Assert.Equal(["Minimum number of reviewers"], waitingOn);
    }

    [Fact]
    public void A_policy_may_be_named_by_its_own_name_and_in_any_case()
    {
        PullRequestItem pr = Pr(evals: [Eval("Status", "queued", name: "SonarCloud"), Eval("Build", "approved", name: "CI")]);

        Assert.True(ReadyToComplete.Judge(pr, ["sonarcloud"]).Ready);
    }

    [Theory]
    [InlineData("Comment requirements", "rejected")]
    [InlineData("Build", "rejected")]
    [InlineData("Build", "queued")]
    public void Anything_else_unpassed_keeps_it_from_ready(string type, string status)
    {
        PullRequestItem pr = Pr(evals: [Eval("Minimum number of reviewers", "rejected"), Eval(type, status, name: "x")]);

        Assert.False(ReadyToComplete.Judge(pr, Votes).Ready);
    }

    [Fact]
    public void Policies_not_read_are_not_known_to_have_passed()
    {
        PullRequestItem pr = new() { MergeStatus = "succeeded", CreationDate = DateTime.UtcNow };

        Assert.False(ReadyToComplete.Judge(pr, Votes).Ready);
    }

    [Fact]
    public void A_draft_or_a_merge_that_is_not_clean_is_never_ready()
    {
        string[] passing = [Eval("Build", "approved", name: "CI")];

        Assert.False(ReadyToComplete.Judge(Pr(draft: true, evals: passing), Votes).Ready);
        Assert.False(ReadyToComplete.Judge(Pr(merge: "conflicts", evals: passing), Votes).Ready);
        Assert.False(ReadyToComplete.Judge(Pr(merge: "queued", evals: passing), Votes).Ready);
    }

    [Fact]
    public void Only_your_own_ready_pull_requests_come_first_and_count_on_the_badge()
    {
        PullRequestItem mine = Pr(evals: [Eval("Build", "approved", name: "CI")]);
        mine.IsReadyToComplete = true;
        PullRequestItem theirs = new() { PullRequestId = 2, IsReadyToComplete = true, CreationDate = DateTime.UtcNow };

        CategorizedPrs cats = PrCategorizationService.Categorize(new PollResult
        {
            ReviewPrs = [theirs], UnstaffedPrs = [], StaffedMyPrs = [mine], UserId = "me",
        }, showApproved: false);

        Assert.Equal([mine], cats.ReadyToMerge);
        Assert.Equal([theirs], cats.ReadyToReview);
        Assert.Equal(2, cats.BadgeCount);
    }

    [Fact]
    public void The_card_says_what_it_still_waits_on()
    {
        Assert.Equal("Can be completed now", new PullRequestItem { IsReadyToComplete = true }.ReadyLine);
        Assert.Equal("Waiting only on Minimum number of reviewers",
            new PullRequestItem { IsReadyToComplete = true, ReadyWaitingOn = ["Minimum number of reviewers"] }.ReadyLine);
    }

    [Fact]
    public void The_policies_offered_are_the_projects_enabled_blocking_branch_policies_by_type()
    {
        using JsonDocument doc = JsonDocument.Parse("""
            {"value":[
              {"isEnabled":true,"isBlocking":true,"type":{"displayName":"Minimum number of reviewers"},"settings":{"scope":[{"refName":"refs/heads/master"}]}},
              {"isEnabled":true,"isBlocking":true,"type":{"displayName":"Minimum number of reviewers"},"settings":{"scope":[{"refName":"refs/heads/release"}]}},
              {"isEnabled":true,"isBlocking":true,"type":{"displayName":"Build"},"settings":{"scope":[{"refName":"refs/heads/master"}]}},
              {"isEnabled":true,"isBlocking":false,"type":{"displayName":"Work item linking"},"settings":{"scope":[{"refName":"refs/heads/master"}]}},
              {"isEnabled":false,"isBlocking":true,"type":{"displayName":"Required reviewers"},"settings":{"scope":[{"refName":"refs/heads/master"}]}},
              {"isEnabled":true,"isBlocking":true,"type":{"displayName":"File size restriction"},"settings":{"scope":[{"repositoryId":"x"}]}}
            ]}
            """);

        Assert.Equal(["Build", "Minimum number of reviewers"], AdoApiClient.ParseBranchPolicyTypes(doc.RootElement));
    }
}
