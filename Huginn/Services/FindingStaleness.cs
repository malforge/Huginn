using System;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>
/// Whether a service finding has stopped failing. The window can be a week long, so a failure
/// that ended days ago is still in it, and ranked beside one failing now it hides what is.
/// </summary>
public static class FindingStaleness
{
    /// <summary>No failure for this long means it stopped, whatever the deploys.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a deploy must have been taking traffic before no failure since it says
    /// anything. A route that fails hourly would otherwise read as stopped the minute a
    /// deploy lands.
    /// </summary>
    public static readonly TimeSpan DeploySettle = TimeSpan.FromHours(1);

    /// <summary>
    /// Stopped when its last failure is a day old, or came before a deploy that has had time to
    /// see traffic. A finding without a last failure, a slow route or a silent resource, never is.
    /// </summary>
    public static bool IsStopped(ServiceFinding finding, Deploy? deploy, DateTimeOffset now) =>
        Reason(finding, deploy, now).Length > 0;

    /// <summary>Why it is stopped, e.g. "stopped: no failure since deploy/20261210-0900". Empty when not.</summary>
    public static string Reason(ServiceFinding finding, Deploy? deploy, DateTimeOffset now)
    {
        if (finding.LastFailed is not { } last) return "";

        if (deploy is not null && last < deploy.At && now - deploy.At >= DeploySettle)
            return $"stopped: no failure since {deploy.Tag}";

        TimeSpan ago = now - last;
        if (ago >= Quiet)
            return $"stopped: last failed {(ago.TotalDays >= 1 ? $"{(int)ago.TotalDays}d" : $"{(int)ago.TotalHours}h")} ago";

        return "";
    }
}
