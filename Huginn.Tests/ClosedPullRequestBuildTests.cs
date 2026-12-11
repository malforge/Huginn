using System.Collections.Generic;
using System.Linq;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

/// <summary>
/// A failed run on a pull request that has since been completed or abandoned can no longer be
/// acted on, so it leaves the list.
/// </summary>
public sealed class ClosedPullRequestBuildTests
{
    private static BuildItem Failure(int id, string branch) => new()
    {
        Id = id,
        DefinitionId = 1,
        SourceBranch = branch,
        Status = "completed",
        Result = BuildResult.Failed,
    };

    [Fact]
    public void A_pull_request_run_names_its_pull_request()
    {
        Assert.Equal(58331, Failure(1, "refs/pull/58331/merge").PullRequestId);
        Assert.Null(Failure(2, "refs/heads/main").PullRequestId);
    }

    [Fact]
    public void Failures_on_completed_or_abandoned_pull_requests_are_dropped()
    {
        List<BuildItem> builds =
        [
            Failure(1, "refs/pull/10/merge"),
            Failure(2, "refs/pull/11/merge"),
            Failure(3, "refs/pull/12/merge"),
            Failure(4, "refs/pull/13/merge"),
            Failure(5, "refs/heads/main"),
        ];
        Dictionary<int, string> statuses = new()
        {
            [10] = "completed",
            [11] = "abandoned",
            [12] = "active",
        };

        List<BuildItem> kept = BuildMonitor.WithoutClosedPullRequests(builds, statuses);

        // 13 could not be read, so it stays rather than vanishing on a guess.
        Assert.Equal([3, 4, 5], kept.Select(b => b.Id));
    }
}
