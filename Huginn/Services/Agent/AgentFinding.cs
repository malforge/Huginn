using System.Collections.Generic;

namespace Huginn.Services.Agent;

/// <summary>One problem on a monitored Azure resource.</summary>
public sealed class AgentFinding
{
    /// <summary>FailureRate, Latency, Dependency or NoTraffic.</summary>
    public string Kind { get; set; } = "";

    public string Resource { get; set; } = "";

    /// <summary>The route or dependency it concerns.</summary>
    public string Subject { get; set; } = "";

    public string Detail { get; set; } = "";

    /// <summary>
    /// What the measurement rests on: how many requests were actually recorded under sampling,
    /// the users seen failing, and when it last failed. Counts marked ~ in detail are estimates.
    /// </summary>
    public string Context { get; set; } = "";

    /// <summary>
    /// Who a failing route fails for, e.g. "old app versions only · iOS, Android". Empty for
    /// other kinds. A missing app version is unknown, not old.
    /// </summary>
    public string Audience { get; set; } = "";

    /// <summary>Only app versions older than the current releases call it this way.</summary>
    public bool OldInstallsOnly { get; set; }

    /// <summary>Every failure was the caller giving up (e.g. 499), the client's doing rather than the server's.</summary>
    public bool CallerGaveUp { get; set; }

    /// <summary>
    /// It has stopped failing, since the newest deploy or for a day and longer than its usual gaps,
    /// and is left out of the server's health.
    /// </summary>
    public bool Stopped { get; set; }

    /// <summary>Why it counts as stopped, e.g. "stopped: no failure since deploy/20261210-0900". Absent when not.</summary>
    public string? StoppedReason { get; set; }

    /// <summary>When it last failed or threw. Absent where not known.</summary>
    public System.DateTimeOffset? LastFailed { get; set; }

    /// <summary>The widest quiet stretch between its failures over the last 30 days, in hours. Absent where not known.</summary>
    public double? LongestGapHours { get; set; }

    /// <summary>When it first failed in the window. Absent where not known.</summary>
    public System.DateTimeOffset? FirstFailed { get; set; }

    /// <summary>Size in the unit of its kind: percent, milliseconds or a failure count.</summary>
    public double Magnitude { get; set; }

    /// <summary>Higher wants attention sooner. Kinds are not comparable by magnitude.</summary>
    public int Severity { get; set; }

    public bool Muted { get; set; }

    /// <summary>The measurement over the window, oldest first.</summary>
    public IReadOnlyList<double> Series { get; set; } = [];

    /// <summary>The series in a phrase: "steady all window", "stepped up 35m ago".</summary>
    public string Trend { get; set; } = "";

    public string PortalUrl { get; set; } = "";
}
