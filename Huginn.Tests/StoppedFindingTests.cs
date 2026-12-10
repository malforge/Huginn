using System;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

/// <summary>
/// A service finding whose failing has stopped, since the newest deploy or for a day, is folded
/// away rather than ranked beside what is failing now.
/// </summary>
public sealed class StoppedFindingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static ServiceFinding Failing(DateTimeOffset? lastFailed, FindingKind kind = FindingKind.FailureRate) => new()
    {
        Kind = kind,
        ResourceName = "prod",
        Subject = "GET /a",
        Detail = "14% of ~1,920 calls failed",
        WindowMinutes = 10080,
        FirstFailed = Now.AddDays(-5),
        LastFailed = lastFailed,
    };

    [Fact]
    public void A_finding_still_failing_is_not_stopped()
    {
        Assert.False(FindingStaleness.IsStopped(Failing(Now.AddMinutes(-20)), deploy: null, Now));
    }

    [Fact]
    public void A_day_without_a_failure_is_stopped_whatever_the_deploys()
    {
        ServiceFinding finding = Failing(Now.AddHours(-25));

        Assert.True(FindingStaleness.IsStopped(finding, deploy: null, Now));
        Assert.Equal("stopped: last failed 1d ago", FindingStaleness.Reason(finding, deploy: null, Now));
    }

    [Fact]
    public void No_failure_since_a_deploy_an_hour_old_is_stopped()
    {
        Deploy deploy = new("deploy/20261210-0900", Now.AddHours(-3));
        ServiceFinding finding = Failing(Now.AddHours(-4));

        Assert.True(FindingStaleness.IsStopped(finding, deploy, Now));
        Assert.Equal("stopped: no failure since deploy/20261210-0900", FindingStaleness.Reason(finding, deploy, Now));
    }

    [Fact]
    public void A_deploy_too_new_to_have_seen_traffic_does_not_stop_it_yet()
    {
        Deploy deploy = new("deploy/20261210-1150", Now.AddMinutes(-10));

        Assert.False(FindingStaleness.IsStopped(Failing(Now.AddMinutes(-30)), deploy, Now));
    }

    [Fact]
    public void A_failure_after_the_deploy_is_not_stopped()
    {
        Deploy deploy = new("deploy/20261210-0900", Now.AddHours(-3));

        Assert.False(FindingStaleness.IsStopped(Failing(Now.AddHours(-1)), deploy, Now));
    }

    [Fact]
    public void Without_a_last_failure_nothing_is_called_stopped()
    {
        Assert.False(FindingStaleness.IsStopped(Failing(null, FindingKind.Latency), deploy: null, Now));
    }

    [Fact]
    public void A_stopped_finding_does_not_color_the_server_line()
    {
        ServiceFinding finding = Failing(Now.AddHours(-25));
        finding.IsStopped = true;

        ServerTile tile = ServerJudge.Judge(null, [finding], Now);

        Assert.Equal(HealthLevel.Green, tile.Level);
    }
}
