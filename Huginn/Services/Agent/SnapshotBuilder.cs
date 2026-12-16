using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Huginn.Models;

namespace Huginn.Services.Agent;

/// <summary>Flattens what the dashboard is showing into the shape an agent reads.</summary>
public static class SnapshotBuilder
{
    /// <summary>One queue of pull requests, named by why they are in it.</summary>
    public record struct PrQueue(string Name, IEnumerable<PullRequestItem> Items);

    /// <summary>One group of builds, named by what is happening to them.</summary>
    public record struct BuildQueue(string Status, IEnumerable<BuildItem> Items);

    /// <summary>The strip as an agent reads it.</summary>
    public static AgentHealth Health(IEnumerable<ReleaseTile> tiles, ServerTile? server, HealthLevel overall, string detail) => new()
    {
        Level = overall.ToString().ToLowerInvariant(),
        Detail = detail,
        Server = server is null ? null : new AgentServerTile
        {
            Level = server.Level.ToString().ToLowerInvariant(),
            Line = server.Line,
            Reasons = [.. server.Reasons],
            Deploy = server.Deploy?.Tag ?? "",
            DeployedAt = server.Deploy?.At,
            DeployCommit = server.Deploy?.Commit ?? "",
            WholeDeploy = server.Deploy?.Whole?.Tag ?? "",
            WholeDeployCommit = server.Deploy?.Whole?.Commit ?? "",
            LiveBuilds = [.. server.Live.Select(b => new AgentLiveBuild { Source = b.Source, Commit = b.Commit, Share = b.Share })],
        },
        Releases =
        [
            .. tiles.Select(t => new AgentReleaseTile
            {
                Release = t.Release.Label,
                Level = t.Level.ToString().ToLowerInvariant(),
                Line = t.Line,
                Reasons = [.. t.Reasons],
                CrashFree = t.CrashFree,
                Baseline = t.Baseline,
                CrashingPerDay = t.CrashingPerDay,
                Worst = t.Worst?.ShortId ?? "",
            }),
        ],
    };

    public static AgentSnapshot Build(
        IEnumerable<AgentSource> sources,
        IEnumerable<PrQueue> prQueues,
        IEnumerable<BuildQueue> buildQueues,
        IEnumerable<SentryIssueItem> crashes,
        IEnumerable<ServiceFinding> findings,
        IEnumerable<IgnoredSubject> suppressed,
        IEnumerable<UnreadableResource> unreadable,
        string webBaseUrl,
        IEnumerable<CurrentRelease>? currentReleases = null,
        IReadOnlyDictionary<string, ReleaseHealth>? releaseHealth = null,
        AgentHealth? health = null,
        IEnumerable<ActiveUsers>? activeUsers = null) => new()
        {
            Health = health,
            ActiveUsers =
            [
                .. (activeUsers ?? []).Select(a => new AgentActiveUsers
                {
                    Source = a.Source,
                    Counts = a.Counts,
                    Last24h = a.Last24h,
                    Last7d = a.Last7d,
                    Last30d = a.Last30d,
                    Last60d = a.Last60d,
                    CountsPeopleOverTime = a.CountsPeopleOverTime,
                    Exact = a.Exact,
                    CoveredDays = a.Reach?.Days,
                    Daily = a.Daily,
                    FirstDay = a.FirstDay,
                    CrashFreeDaily = a.CrashFreeDaily,
                }),
            ],
            GeneratedAt = DateTimeOffset.UtcNow,
            HuginnVersion = Assembly.GetEntryAssembly()?
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion?.Split('+')[0] ?? "",
            Sources = [.. sources],
            PullRequests =
            [
                .. prQueues.SelectMany(q => q.Items.Select(pr => new AgentPullRequest
                {
                    Id = pr.PullRequestId,
                    Title = pr.Title,
                    Repository = pr.RepositoryName,
                    Author = pr.CreatedByName,
                    Age = pr.Age,
                    Queue = q.Name,
                    IsDraft = pr.IsDraft,
                    Head = pr.HeadCommit,
                    MergeStatus = pr.MergeStatus,
                    ReadyToComplete = pr.IsReadyToComplete,
                    WaitingOn = pr.ReadyWaitingOn.Count > 0 ? [.. pr.ReadyWaitingOn] : null,
                    Unpassed = pr.Policies.Where(p => p.IsBlocking && !p.Passed).Select(p => $"{p.Label}: {p.Status}").ToList()
                        is { Count: > 0 } unpassed ? unpassed : null,
                    Votes = pr.VoteSummary,
                    Pipeline = pr.PipelineLabel,
                    Url = pr.DevOpsUrl(webBaseUrl),
                })),
            ],
            Builds =
            [
                .. buildQueues.SelectMany(q => q.Items.Select(b => new AgentBuild
                {
                    Definition = b.DefinitionName,
                    Branch = b.BranchShortName,
                    RequestedBy = b.RequestedBy,
                    Age = b.Age,
                    FinishedAt = b.FinishTime,
                    Status = q.Status,
                    Retrying = b.RetryInProgress,
                    Url = b.WebUrl,
                    RetryUrl = b.RetryBuildUrl,
                })),
            ],
            CurrentReleases =
            [
                .. (currentReleases ?? []).Select(r => new AgentRelease
                {
                    Project = r.Project,
                    Package = r.Package,
                    Platform = r.Platform,
                    Version = r.Version,
                    Label = r.Label,
                    Release = r.Release,
                    Users = r.Users,
                    CrashFreeUsers24h = releaseHealth?.GetValueOrDefault(r.Release)?.CrashFreeUsers,
                    SessionUsers24h = releaseHealth?.GetValueOrDefault(r.Release)?.Users ?? 0,
                    Health = releaseHealth?.GetValueOrDefault(r.Release)?.Summary ?? "",
                }),
            ],
            Crashes =
            [
                .. crashes.Select(c => new AgentCrash
                {
                    ShortId = c.ShortId,
                    Title = c.Title,
                    Culprit = c.Culprit,
                    Project = c.ProjectSlug,
                    Level = c.Level,
                    Kind = c.IsCrash ? "crash" : "report",
                    Events = c.EventCount,
                    Users = c.UserCount,
                    RecentEvents = c.RecentEventCount,
                    RecentUsers = c.RecentUserCount,
                    RecentWindow = SentryIssueItem.RecentWindow,
                    FirstSeen = c.FirstSeen,
                    LastSeen = c.LastSeen,
                    Releases = c.ReleaseSummary,
                    OnCurrentRelease = c.IsReleaseJudged ? c.IsOnCurrentRelease : null,
                    CurrentReleaseUsers24h = c.CurrentReleaseUsers24h,
                    CurrentReleaseUsers7d = c.CurrentReleaseUsers7d,
                    CurrentReleases = c.CurrentReleasesHit,
                    FixState = char.ToLowerInvariant(c.FixState.ToString()[0]) + c.FixState.ToString()[1..],
                    Fix = c.FixLine,
                    SameAs = c.SameAsLine,
                    PullRequest = c.Reference.PullRequestId,
                    WorkItem = c.Reference.WorkItemId,
                    Raised = c.IsFlagged,
                    RaisedReason = c.FlagReason,
                    Muted = c.IsMuted,
                    AssignedTo = !c.IsAssigned ? ""
                        : c.AssigneeIsTeam ? $"team {c.AssigneeName}" : c.AssigneeName,
                    SetAside = c.IsSetAside,
                    Series = c.EventSeries,
                    SeriesBucketMinutes = c.SeriesBucketMinutes,
                    Trend = c.TrendVerdict,
                    Url = c.Permalink,
                }),
            ],
            Unreadable =
            [
                .. unreadable.Select(u => new AgentUnreadable
                {
                    Name = u.Name,
                    Reason = u.Reason,
                    NeedsSignIn = u.NeedsSignIn,
                }),
            ],
            Suppressed =
            [
                .. suppressed.Select(i => new AgentSuppressed
                {
                    Subject = i.Subject,
                    Resource = i.Resource,
                    Reason = i.Pattern,
                    Calls = i.Calls,
                }),
            ],
            Services =
            [
                .. findings.Select(f => new AgentFinding
                {
                    Kind = f.Kind.ToString(),
                    Resource = f.ResourceName,
                    Subject = f.Subject,
                    Detail = f.Detail,
                    Context = f.Context,
                    Audience = f.Audience,
                    OldInstallsOnly = f.IsOldInstallsOnly,
                    CallerGaveUp = f.IsCallerGaveUp,
                    FirstFailed = f.FirstFailed,
                    LastFailed = f.LastFailed,
                    LongestGapHours = f.LongestGap?.TotalHours,
                    Stopped = f.IsStopped,
                    StoppedReason = f.IsStopped ? f.StoppedReason : null,
                    Magnitude = f.Magnitude,
                    Severity = f.Severity,
                    Muted = f.IsMuted,
                    Series = f.SeriesValues,
                    Trend = f.TrendVerdict,
                    PortalUrl = f.PortalUrl,
                }),
            ],
        };
}
