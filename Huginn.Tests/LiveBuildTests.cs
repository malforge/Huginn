using System;
using System.Linq;
using System.Text.Json;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class LiveBuildTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private const string Release = "82d1d711a9d5b7702b19e600170ba5f8585159cf";
    private const string Previous = "1e3d822fca744a4043fb50b1277364c1b636e748";
    private const string Hotfix = "74af818aa0b1c2d3e4f5a6b7c8d9e0f1a2b3c4d5";
    private const string Master = "5f2c0a1bb0b1c2d3e4f5a6b7c8d9e0f1a2b3c4d5";

    private const string ReleaseTag = "prod-release/20261215-1947-226609";
    private const string PreviousTag = "prod-release/20261208-1914-223233";
    private const string HotfixTag = "prod-hotfix/20261216-1149-226700";

    private static readonly DeployTag[] History =
    [
        new(ReleaseTag, Release, true),
        new("prod-hotfix/20261209-1149-223691", "aaaaaaa0b1c2d3e4f5a6b7c8d9e0f1a2b3c4d5e6", false),
        new(PreviousTag, Previous, true),
    ];

    /// <summary>The newest deploy is the whole release <paramref name="ago"/> before now.</summary>
    private static Deploy Released(TimeSpan ago)
    {
        Deploy whole = new(ReleaseTag, Now - ago, Release);
        return whole with { Whole = whole, Tags = History };
    }

    /// <summary>A partial deploy <paramref name="ago"/> before now, three hours by default, after the whole release a day ago.</summary>
    private static Deploy Hotfixed(TimeSpan? ago = null)
    {
        Deploy whole = new(ReleaseTag, Now.AddDays(-1), Release);
        return new Deploy(HotfixTag, Now - (ago ?? TimeSpan.FromHours(3)), Hotfix)
        {
            Whole = whole,
            Tags = [new(HotfixTag, Hotfix, false), .. History],
        };
    }

    private static LiveBuild Live(string commit, params string[] seen) =>
        new("prod › mobile", commit, 1, seen.Length == 0 ? [commit] : seen);

    [Fact]
    public void The_build_answering_most_requests_is_the_live_one()
    {
        QueryTable versions = new(["version", "calls"],
        [
            [$"1.0.0+{Previous}", "120"],
            [$"1.0.0+{Release}", "880"],
        ]);

        LiveBuild? live = AppInsightsMonitor.FromVersions("prod › mobile", versions);

        Assert.NotNull(live);
        Assert.Equal(Release, live.Commit);
        Assert.Equal(0.88, live.Share, 3);
        Assert.Equal([Release, Previous], live.Commits);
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
        QueryTable versions = new(["version", "calls"], [[$"1.0.0+{Release}", "300"], ["1.0.0", "700"]]);

        Assert.Equal(1, AppInsightsMonitor.FromVersions("prod › mobile", versions)!.Share, 3);
    }

    [Fact]
    public void An_annotated_tag_points_at_its_peeled_commit_and_a_lightweight_one_at_itself()
    {
        using JsonDocument listing = JsonDocument.Parse($$"""
            {"value": [
              {"name": "refs/tags/{{ReleaseTag}}", "objectId": "ffff000011112222333344445555666677778888", "peeledObjectId": "{{Release}}"},
              {"name": "refs/tags/{{PreviousTag}}", "objectId": "{{Previous}}"}
            ]}
            """);

        AdoApiClient.TagRef[] tags = [.. AdoApiClient.TagRefs(listing.RootElement, whole: true)];

        Assert.Equal((ReleaseTag, Release, true), (tags[0].Name, tags[0].Commit, tags[0].Annotated));
        Assert.Equal((PreviousTag, Previous, false), (tags[1].Name, tags[1].Commit, tags[1].Annotated));
        Assert.Equal("ffff000011112222333344445555666677778888", tags[0].ObjectId);
        Assert.All(tags, t => Assert.True(t.Whole));
    }

    [Fact]
    public void The_whole_deploy_being_live_is_said_and_stays_green()
    {
        ServerTile tile = ServerJudge.Judge(Released(TimeSpan.FromHours(14)), [], Now, [Live(Release)]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("deployed 14h ago, build 82d1d71 live", tile.Line);
    }

    [Fact]
    public void A_short_commit_on_either_side_still_matches()
    {
        ServerTile tile = ServerJudge.Judge(Released(TimeSpan.FromHours(14)), [], Now, [Live("82d1d711a")]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("build 82d1d71 live", tile.Line);
    }

    [Fact]
    public void The_previous_deploy_still_live_an_hour_after_a_whole_one_is_amber()
    {
        ServerTile tile = ServerJudge.Judge(Released(TimeSpan.FromHours(3)), [], Now, [Live(Previous)]);

        Assert.Equal(HealthLevel.Amber, tile.Level);
        Assert.Contains($"deployed 3h ago, but build 1e3d822 from {PreviousTag} is live", tile.Line);
        Assert.Contains($"build 1e3d822 from {PreviousTag} is live, not 82d1d71 from {ReleaseTag}", tile.Reasons);
    }

    [Fact]
    public void A_partial_deploy_that_left_the_service_alone_is_not_held_against_it()
    {
        ServerTile tile = ServerJudge.Judge(Hotfixed(), [], Now, [Live(Release)]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains($"{HotfixTag} deployed 3h ago, build 82d1d71 live", tile.Line);
    }

    [Fact]
    public void A_partial_deploy_that_reached_the_service_is_current()
    {
        ServerTile tile = ServerJudge.Judge(Hotfixed(), [], Now, [Live(Hotfix)]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("build 74af818 live", tile.Line);
    }

    [Fact]
    public void Behind_the_whole_deploy_is_amber_even_just_after_a_newer_partial_one()
    {
        ServerTile tile = ServerJudge.Judge(Hotfixed(TimeSpan.FromMinutes(20)), [], Now, [Live(Previous)]);

        Assert.Equal(HealthLevel.Amber, tile.Level);
        Assert.Contains($"build 1e3d822 from {PreviousTag} is live, not 82d1d71 from {ReleaseTag}", tile.Reasons);
    }

    [Fact]
    public void An_older_partial_deploy_still_live_after_a_whole_one_is_amber()
    {
        ServerTile tile = ServerJudge.Judge(Released(TimeSpan.FromHours(3)), [], Now, [Live("aaaaaaa0b1c2d3e4f5a6b7c8d9e0f1a2b3c4d5e6")]);

        Assert.Equal(HealthLevel.Amber, tile.Level);
        Assert.Contains("but build aaaaaaa from prod-hotfix/20261209-1149-223691 is live", tile.Line);
    }

    [Fact]
    public void Only_tags_under_the_first_prefix_are_whole_and_all_are_ordered_newest_first()
    {
        using JsonDocument releases = JsonDocument.Parse($$"""
            {"value": [
              {"name": "refs/tags/{{PreviousTag}}", "objectId": "{{Previous}}"},
              {"name": "refs/tags/{{ReleaseTag}}", "objectId": "{{Release}}"}
            ]}
            """);
        using JsonDocument hotfixes = JsonDocument.Parse($$"""
            {"value": [
              {"name": "refs/tags/prod-hotfix/20261209-1149-223691", "objectId": "aaaaaaa0b1c2d3e4f5a6b7c8d9e0f1a2b3c4d5e6"},
              {"name": "refs/tags/{{HotfixTag}}", "objectId": "{{Hotfix}}"}
            ]}
            """);

        var ordered = AdoApiClient.Arrange(
            [("prod-release/", releases.RootElement), ("prod-hotfix/", hotfixes.RootElement)],
            ["prod-release/", "prod-hotfix/"]);

        Assert.Equal([HotfixTag, ReleaseTag, "prod-hotfix/20261209-1149-223691", PreviousTag], ordered.Select(t => t.Name));
        Assert.Equal([false, true, false, true], ordered.Select(t => t.Whole));
        Assert.Equal(ReleaseTag, AdoApiClient.NewestWhole(ordered)!.Name);
    }

    [Fact]
    public void A_whole_deploy_still_rolling_out_is_not_amber()
    {
        ServerTile tile = ServerJudge.Judge(Released(TimeSpan.FromMinutes(20)), [], Now, [Live(Previous, Previous, Release)]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("deployed 20m ago, build 82d1d71 rolling out", tile.Line);
    }

    [Fact]
    public void A_fresh_whole_deploy_not_seen_answering_yet_says_the_old_build_is_still_live()
    {
        ServerTile tile = ServerJudge.Judge(Released(TimeSpan.FromMinutes(20)), [], Now, [Live(Previous)]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("deployed 20m ago, build 1e3d822 still live", tile.Line);
    }

    [Fact]
    public void A_build_no_older_deploy_tag_names_is_only_named_and_each_service_says_where()
    {
        LiveBuild beta = new("beta › mobile", Master, 1, [Master]);

        ServerTile tile = ServerJudge.Judge(Released(TimeSpan.FromHours(14)), [], Now, [Live(Release), beta]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("build 82d1d71 live on prod › mobile, build 5f2c0a1 live on beta › mobile", tile.Line);
        Assert.DoesNotContain("not a tagged deploy", tile.Line);
    }

    [Fact]
    public void A_deploy_without_a_known_whole_deploy_only_names_the_live_build()
    {
        Deploy untagged = new(ReleaseTag, Now.AddHours(-3));

        ServerTile tile = ServerJudge.Judge(untagged, [], Now, [Live(Previous)]);

        Assert.Equal(HealthLevel.Green, tile.Level);
        Assert.Contains("deployed 3h ago, build 1e3d822 live", tile.Line);
    }

    [Fact]
    public void Without_a_deploy_the_live_build_is_still_named()
    {
        ServerTile tile = ServerJudge.Judge(null, [], Now, [Live(Release)]);

        Assert.Equal("Server · deploy unknown, build 82d1d71 live", tile.Line);
    }

    [Fact]
    public void The_agent_snapshot_carries_the_deploy_commit_and_the_live_builds()
    {
        ServerTile tile = ServerJudge.Judge(Released(TimeSpan.FromHours(14)), [], Now, [Live(Release)]);

        var server = Huginn.Services.Agent.SnapshotBuilder.Health([], tile, tile.Level, "").Server!;

        Assert.Equal(Release, server.DeployCommit);
        Assert.Equal((Release, 1.0), (server.LiveBuilds.Single().Commit, server.LiveBuilds.Single().Share));
    }

    [Fact]
    public void After_a_partial_deploy_the_agent_snapshot_names_the_whole_deploy_the_build_is_judged_against()
    {
        ServerTile tile = ServerJudge.Judge(Hotfixed(), [], Now, [Live(Release)]);

        var server = Huginn.Services.Agent.SnapshotBuilder.Health([], tile, tile.Level, "").Server!;

        Assert.Equal((HotfixTag, Hotfix), (server.Deploy, server.DeployCommit));
        Assert.Equal((ReleaseTag, Release), (server.WholeDeploy, server.WholeDeployCommit));
    }
}
