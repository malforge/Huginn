using System.Collections.Generic;
using System;

namespace Huginn.Services.Agent;

/// <summary>A Sentry issue, with the reach and shape that decide whether it matters.</summary>
public sealed class AgentCrash
{
    public string ShortId { get; set; } = "";

    public string Title { get; set; } = "";

    public string Culprit { get; set; } = "";

    public string Project { get; set; } = "";

    public string Level { get; set; } = "";

    /// <summary>"crash" for fatal and error, "report" for warning and info.</summary>
    public string Kind { get; set; } = "";

    /// <summary>Every event since Sentry first saw it, as Sentry itself counts them.</summary>
    public int Events { get; set; }

    /// <summary>Everyone it has ever reached, which is what the list is ranked by.</summary>
    public int Users { get; set; }

    /// <summary>Events within <see cref="RecentWindow"/>.</summary>
    public int RecentEvents { get; set; }

    /// <summary>People reached within <see cref="RecentWindow"/>: whether it is still going.</summary>
    public int RecentUsers { get; set; }

    /// <summary>The window the recent counts cover, e.g. "14d". Only issues seen in it are listed.</summary>
    public string RecentWindow { get; set; } = "";

    /// <summary>When Sentry first saw it.</summary>
    public DateTimeOffset FirstSeen { get; set; }

    public DateTimeOffset LastSeen { get; set; }

    /// <summary>App versions it has been seen in, e.g. "4.1.0 → 4.9.1".</summary>
    public string Releases { get; set; } = "";

    /// <summary>
    /// Seen on the current release of any platform in the last 7 days. False means only older
    /// releases have it. Absent when its project's current release is not known.
    /// </summary>
    public bool? OnCurrentRelease { get; set; }

    /// <summary>People it reached on the current releases in the last 24 hours.</summary>
    public int CurrentReleaseUsers24h { get; set; }

    /// <summary>People it reached on the current releases in the last 7 days.</summary>
    public int CurrentReleaseUsers7d { get; set; }

    /// <summary>Which current releases it is on, e.g. "iOS 4.12.1, Android 4.12.0".</summary>
    public string CurrentReleases { get; set; } = "";

    /// <summary>Where its fix stands: unowned, inProgress, blocked, fixedNotReleased or released.</summary>
    public string FixState { get; set; } = "";

    /// <summary>The fix state in words, e.g. "fixed in !4321, not released yet". Empty when unowned.</summary>
    public string Fix { get; set; } = "";

    /// <summary>The pull request its notes name as the fix. Absent when none.</summary>
    public int? PullRequest { get; set; }

    /// <summary>The work item its notes name. Absent when none.</summary>
    public int? WorkItem { get; set; }

    /// <summary>
    /// An older unresolved issue in its project with the same title that someone is on, which this
    /// may be the same crash as under a new id, with where its fix stands. Empty when there is none.
    /// </summary>
    public string SameAs { get; set; } = "";

    /// <summary>Huginn is pointing at this one.</summary>
    public bool Raised { get; set; }

    /// <summary>Why it was raised: new, regressed or worse. Empty when not raised.</summary>
    public string RaisedReason { get; set; } = "";

    public bool Muted { get; set; }

    /// <summary>Who it is assigned to: a person's name or "team ...". Empty when nobody.</summary>
    public string AssignedTo { get; set; } = "";

    /// <summary>
    /// Assigned to someone, so left out of what to pick up, like a muted one. It is raised
    /// again if it regresses or its recent reach doubles.
    /// </summary>
    public bool SetAside { get; set; }

    /// <summary>Event counts per bucket over the last 24 hours, oldest first.</summary>
    public IReadOnlyList<double> Series { get; set; } = [];

    public int SeriesBucketMinutes { get; set; }

    /// <summary>The series in a phrase: "constant", "one burst 3h ago", "easing off".</summary>
    public string Trend { get; set; } = "";

    public string Url { get; set; } = "";
}
