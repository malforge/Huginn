using System;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class LiveBuildTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private const string Tagged = "82d1d711a9d5b7702b19e600170ba5f8585159cf";
    private const string Older = "1e3d822fca744a4043fb50b1277364c1b636e748";

    private static Deploy DeployedAgo(TimeSpan ago) => new("prod-release/20261215-1947-226609", Now - ago, Tagged);

    private static LiveBuild Live(string commit, params string[] seen) =>
        new("prod › mobile", commit, 1, seen.Length == 0 ? [commit] : seen);

    [Fact]
    public void The_build_answering_most_requests_is_the_live_one()
    {
        QueryTable versions = new(["version", "calls"],
        [
            [$"1.0.0+{Older}", "120"],
            [$"1.0.0+{Tagged}", "880"],
        ]);

        LiveBuild? live = AppInsightsMonitor.FromVersions("prod › mobile", versions);

        Assert.NotNull(live);
        Assert.Equal(Tagged, live.Commit);
        Assert.Equal(0.88, live.Share, 3);
        Assert.Equal([Tagged, Older], live.Commits);
        Assert.Equal("82d1d71", live.Short);
    }

    [Fact]
    public void A_version_without_a_commit_names_no_build()
    {
        QueryTable versions = new(["version", "calls"], [["1.0.0", "500"], ["", "20"]]);

        Assert.Null(AppInsightsMonitor.FromVersions("prod › mobile", versions));
    }

    [Fact]
    public void Versions_without_a_commit_do_not_count_toward_the_share()
    {
        QueryTable versions = new(["version", "calls"], [[$"1.0.0+{Tagged}", "300"], ["1.0.0", "700"]]);

        Assert.Equal(1, AppInsightsMonitor.FromVersions("prod › mobile", versions)!.Share, 3);
    }

    [Fact]
    public void The_deployed_build_being_live_is_said_and_stays_green()
    {
        ServerTile tile = ServerJudge.Judge(DeployedAgo(TimeSpan.FromHours(14)), [], Now, [Live(Tagged)]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("deployed 14h ago, build 82d1d71 live", tile.Line);
    }

    [Fact]
    public void A_short_commit_on_either_side_still_matches()
    {
        ServerTile tile = ServerJudge.Judge(DeployedAgo(TimeSpan.FromHours(14)), [], Now, [Live("82d1d711a")]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("build 82d1d71 live", tile.Line);
    }

    [Fact]
    public void Another_build_live_an_hour_after_the_deploy_is_amber()
    {
        ServerTile tile = ServerJudge.Judge(DeployedAgo(TimeSpan.FromHours(3)), [], Now, [Live(Older)]);

        Assert.Equal(HealthLevel.Amber, tile.Level);
        Assert.Contains("deployed 3h ago, but build 1e3d822 is live", tile.Line);
        Assert.Contains("build 1e3d822 is live, not 82d1d71 that prod-release/20261215-1947-226609 tagged", tile.Reasons);
    }

    [Fact]
    public void A_deploy_still_rolling_out_is_not_amber()
    {
        ServerTile tile = ServerJudge.Judge(DeployedAgo(TimeSpan.FromMinutes(20)), [], Now, [Live(Older, Older, Tagged)]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("deployed 20m ago, build 82d1d71 rolling out", tile.Line);
    }

    [Fact]
    public void A_fresh_deploy_not_seen_answering_yet_says_the_old_build_is_still_live()
    {
        ServerTile tile = ServerJudge.Judge(DeployedAgo(TimeSpan.FromMinutes(20)), [], Now, [Live(Older)]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("deployed 20m ago, build 1e3d822 still live", tile.Line);
    }

    [Fact]
    public void A_deploy_whose_commit_is_unknown_only_names_the_live_build()
    {
        Deploy untagged = new("prod-release/20261215-1947-226609", Now.AddHours(-3));

        ServerTile tile = ServerJudge.Judge(untagged, [], Now, [Live(Older)]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("deployed 3h ago, build 1e3d822 live", tile.Line);
    }

    [Fact]
    public void Without_a_deploy_the_live_build_is_still_named()
    {
        ServerTile tile = ServerJudge.Judge(null, [], Now, [Live(Tagged)]);

        Assert.Equal("Server · deploy unknown, build 82d1d71 live", tile.Line);
    }
}
