using System;
using System.Collections.Generic;
using System.Linq;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>
/// Whether a service finding has stopped failing. The window can be a week long, so a failure
/// that ended days ago is still in it, and ranked beside one failing now it hides what is.
/// </summary>
/// <remarks>
/// Quiet only means stopped once it is longer than the finding's own rhythm: a weekly job, or a
/// failure that only happens at weekends, is quiet for days between failures without having
/// stopped. Its <see cref="ServiceFinding.LongestGap"/> sets the bar.
/// </remarks>
public static class FindingStaleness
{
    /// <summary>No failure for this long means it stopped, unless its longest gap says otherwise.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a deploy must have been taking traffic before no failure since it says
    /// anything. A route that fails hourly would otherwise read as stopped the minute a
    /// deploy lands.
    /// </summary>
    public static readonly TimeSpan DeploySettle = TimeSpan.FromHours(1);

    /// <summary>How many of its longest gaps a finding must stay quiet before it counts as stopped.</summary>
    public const double GapFactor = 1.5;

    /// <summary>
    /// Stopped when its last failure is a day old, or came before a deploy that has had time to
    /// see traffic, and either way longer ago than its longest gap allows. A finding without a
    /// last failure, a slow route or a silent resource, never is.
    /// </summary>
    public static bool IsStopped(ServiceFinding finding, Deploy? deploy, DateTimeOffset now) =>
        Reason(finding, deploy, now).Length > 0;

    /// <summary>Why it is stopped, e.g. "stopped: no failure since deploy/20261210-0900". Empty when not.</summary>
    public static string Reason(ServiceFinding finding, Deploy? deploy, DateTimeOffset now)
    {
        if (finding.LastFailed is not { } last) return "";

        TimeSpan rhythm = finding.LongestGap is { } gap ? gap * GapFactor : TimeSpan.Zero;

        if (deploy is not null && last < deploy.At && now - deploy.At >= Max(DeploySettle, rhythm))
            return $"stopped: no failure since {deploy.Tag}{Because(finding, rhythm, DeploySettle)}";

        TimeSpan ago = now - last;
        if (ago >= Max(Quiet, rhythm))
            return $"stopped: last failed {Span(ago)} ago{Because(finding, rhythm, Quiet)}";

        return "";
    }

    /// <summary>
    /// The widest quiet stretch between failing hours, in any order. Null for fewer than two,
    /// where there is no rhythm to go by.
    /// </summary>
    public static TimeSpan? LongestGap(IEnumerable<DateTimeOffset> failingHours)
    {
        List<DateTimeOffset> hours = [.. failingHours.Distinct().Order()];
        if (hours.Count < 2) return null;

        return hours.Zip(hours.Skip(1), (a, b) => b - a).Max();
    }

    /// <summary>Names the longest gap where it, rather than the fixed rule, set the bar.</summary>
    private static string Because(ServiceFinding finding, TimeSpan rhythm, TimeSpan rule) =>
        finding.LongestGap is { } gap && rhythm > rule ? $", longest gap before {Span(gap)}" : "";

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static string Span(TimeSpan span) =>
        span.TotalDays >= 1 ? $"{(int)span.TotalDays}d" : $"{(int)span.TotalHours}h";
}
