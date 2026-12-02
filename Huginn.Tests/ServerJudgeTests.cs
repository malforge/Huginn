using System;
using Huginn.Models;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class ServerJudgeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Deployed 14 hours ago, inside a 24-hour window.</summary>
    private static readonly Deploy Recent = new("deploy/20261201-2010-1002", Now.AddHours(-14));

    private static ServiceFinding Route(
        string subject, DateTimeOffset firstFailed, long versioned = 0, long onCurrent = 0, long gaveUp = 0,
        bool muted = false, FindingKind kind = FindingKind.FailureRate) => new()
    {
        Kind = kind,
        ResourceName = "prod",
        Subject = subject,
        Detail = "14% of ~1,920 calls failed",
        WindowMinutes = 1440,
        HasAudience = kind == FindingKind.FailureRate,
        Failed = 270,
        FirstFailed = firstFailed,
        FailedWithAppVersion = versioned,
        FailedOnCurrentAppVersions = onCurrent,
        FailedCallerGaveUp = gaveUp,
        CurrentVersionsKnown = true,
        IsMuted = muted,
    };

    [Fact]
    public void A_failure_that_started_after_the_deploy_is_red()
    {
        ServerTile tile = ServerJudge.Judge(Recent, [Route("GET /a", Now.AddHours(-3))], Now);

        Assert.Equal(HealthLevel.Red, tile.Level);
    }

    [Fact]
    public void A_failure_already_going_before_the_deploy_is_amber()
    {
        ServerTile tile = ServerJudge.Judge(Recent, [Route("GET /a", Now.AddHours(-20))], Now);

        Assert.Equal(HealthLevel.Amber, tile.Level);
    }

    [Fact]
    public void Nothing_failing_in_the_day_before_the_deploy_is_new_since_it_whatever_the_window()
    {
        ServiceFinding finding = Route("GET /a", Now.AddMinutes(-30));
        finding = new ServiceFinding
        {
            Kind = finding.Kind, Subject = finding.Subject, Detail = finding.Detail, WindowMinutes = 60,
            HasAudience = true, Failed = 270, FirstFailed = finding.FirstFailed, CurrentVersionsKnown = true,
            FailedBeforeDeploy = 0,
        };

        Assert.Equal(HealthLevel.Red, ServerJudge.Judge(Recent, [finding], Now).Level);
    }

    [Fact]
    public void Failures_in_the_day_before_the_deploy_make_it_an_older_fault()
    {
        ServiceFinding finding = Route("GET /a", Now.AddHours(-3));
        finding.FailedBeforeDeploy = 40;

        Assert.Equal(HealthLevel.Amber, ServerJudge.Judge(Recent, [finding], Now).Level);
    }

    [Fact]
    public void A_deploy_older_than_the_window_cannot_tell_new_from_old_so_nothing_is_called_new()
    {
        Deploy old = new("deploy/20261120-0900-1001", Now.AddDays(-12));

        ServerTile tile = ServerJudge.Judge(old, [Route("GET /a", Now.AddHours(-3))], Now);

        Assert.Equal(HealthLevel.Amber, tile.Level);
    }

    [Fact]
    public void Old_installs_and_callers_giving_up_and_muted_findings_leave_the_server_green()
    {
        ServerTile tile = ServerJudge.Judge(Recent,
        [
            Route("GET /retired", Now.AddHours(-3), versioned: 270, onCurrent: 0),
            Route("GET /search", Now.AddHours(-3), gaveUp: 270),
            Route("GET /known", Now.AddHours(-3), muted: true),
        ], Now);

        Assert.Equal(HealthLevel.Green, tile.Level);
    }

    [Fact]
    public void Latency_and_traffic_findings_are_not_failures_and_do_not_color_the_server()
    {
        ServerTile tile = ServerJudge.Judge(Recent, [Route("GET /slow", Now.AddHours(-3), kind: FindingKind.Latency)], Now);

        Assert.Equal(HealthLevel.Green, tile.Level);
    }

    [Fact]
    public void The_server_tile_reads_in_one_line_with_the_deploy_and_the_worst_failure()
    {
        ServerTile tile = ServerJudge.Judge(Recent, [Route("GET /a", Now.AddHours(-3))], Now);

        Assert.Equal(
            "Server · deploy/20261201-2010-1002 deployed 14h ago · worst: GET /a, 14% of ~1,920 calls failed, new since the deploy, app version unknown",
            tile.Line);
    }

    [Fact]
    public void Without_a_known_deploy_the_tile_still_judges_the_failures()
    {
        ServerTile tile = ServerJudge.Judge(null, [Route("GET /a", Now.AddHours(-3))], Now);

        Assert.Equal(HealthLevel.Amber, tile.Level);
        Assert.StartsWith("Server · deploy unknown · worst: GET /a", tile.Line);
    }
}
