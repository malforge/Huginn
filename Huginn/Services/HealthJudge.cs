using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>
/// Decides how a current release is doing: green, amber or red, and why.
/// </summary>
/// <remarks>
/// Red means bad and nobody on it. A crash someone has taken, or one muted, is known about, so it
/// is amber however big it is: a warning that stays red while the fix is on its way is a warning
/// people learn to ignore.
/// </remarks>
public static class HealthJudge
{
    /// <summary>Share of the release's people today a single crash must reach to count.</summary>
    public const double CrashShare = 0.001;

    /// <summary>People a single crash must reach today to count, however small the release.</summary>
    public const int CrashFloor = 10;

    /// <summary>Drop in crash-free share below the previous release at the same age that is amber.</summary>
    public const double RateDropAmber = 0.002;

    /// <summary>Drop in crash-free share below the previous release at the same age that is red.</summary>
    public const double RateDropRed = 0.005;

    /// <summary>
    /// People a release and its baseline each need in sessions before their rates are compared.
    /// A release an hour old has a handful, and one crash among them reads as a collapse.
    /// </summary>
    public const int MinimumSessionUsers = 500;

    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    /// <param name="today">Sessions on the release over the last 24 hours.</param>
    /// <param name="toDate">Sessions on the release since it was made.</param>
    /// <param name="previousAtSameAge">
    /// Sessions on the previous release over the same span from when it was made, so a release a
    /// day old is compared with the previous one's first day rather than with its settled week.
    /// </param>
    /// <param name="sharedWith">
    /// Other current releases under the same name, e.g. another platform. Sessions cannot be told
    /// apart by platform, so the rate is theirs together: it is shown as such and judges nothing.
    /// </param>
    public static ReleaseTile Judge(
        CurrentRelease release,
        ReleaseHealth? today,
        ReleaseHealth? toDate,
        ReleaseHealth? previousAtSameAge,
        IEnumerable<SentryIssueItem> issues,
        IReadOnlyCollection<CurrentRelease>? sharedWith = null)
    {
        bool shared = sharedWith is { Count: > 0 };
        HealthLevel level = HealthLevel.Green;
        List<string> reasons = [];

        void Raise(HealthLevel to, string why)
        {
            if (to > level) level = to;
            reasons.Add(why);
        }

        double? rate = toDate?.CrashFreeUsers ?? today?.CrashFreeUsers;
        double? baseline = previousAtSameAge?.CrashFreeUsers;
        if (!shared && toDate?.CrashFreeUsers is { } now && baseline is { } then
            && toDate.Users >= MinimumSessionUsers && previousAtSameAge!.Users >= MinimumSessionUsers)
        {
            double drop = then - now;
            if (drop >= RateDropRed) Raise(HealthLevel.Red, $"crash-free {Points(-drop)} points below the previous release");
            else if (drop >= RateDropAmber) Raise(HealthLevel.Amber, $"crash-free {Points(-drop)} points below the previous release");
        }

        int? crashing = today?.CrashFreeUsers is { } r
            ? (int)Math.Round(today.Users * (1 - r))
            : null;

        // Shared sessions count both platforms' people, which would set the bar too high for
        // either one alone, so only the fixed floor applies.
        int floor = shared ? CrashFloor : Math.Max(CrashFloor, (int)Math.Ceiling((today?.Users ?? 0) * CrashShare));

        List<(SentryIssueItem Issue, int Day)> crashes =
        [
            .. issues
                .Where(i => i.IsCrash && i.ReachByRelease.ContainsKey(release.Key))
                .Select(i => (Issue: i, Day: i.ReachByRelease[release.Key].Day))
                .OrderByDescending(x => x.Day)
                .ThenByDescending(x => x.Issue.ReachByRelease[release.Key].Week),
        ];

        foreach ((SentryIssueItem issue, int day) in crashes.Where(x => x.Day >= floor))
        {
            string why = $"{issue.ShortCode} reached {People(day)} today";
            if (IsOwned(issue, release)) Raise(HealthLevel.Amber, $"{why}, {Owner(issue, release)}");
            // Unread notes may name the fix, so not knowing is amber until they are read,
            // which for a crash like this is within a poll or two.
            else if (!issue.NotesRead && !issue.IsAssigned) Raise(HealthLevel.Amber, $"{why}, notes not read yet");
            else Raise(HealthLevel.Red, $"{why}, unowned");
        }

        SentryIssueItem? worst = crashes.Count > 0 ? crashes[0].Issue : null;
        int worstDay = crashes.Count > 0 ? crashes[0].Day : 0;
        int worstWeek = worst is null ? 0 : worst.ReachByRelease[release.Key].Week;

        List<string> parts = [release.Label];
        if (rate is { } shown)
        {
            string change = baseline is { } b ? $" ({Arrow(shown - b)})" : "";
            string with = shared ? $" with {string.Join(", ", sharedWith!.Select(o => o.Platform))}" : "";
            parts.Add($"{(shown * 100).ToString("0.0", English)}%{change}{with}");
            if (crashing is { } c) parts.Add($"{c.ToString("N0", English)} crashing/day{with}");
        }
        else
        {
            parts.Add("no sessions");
        }

        // Nobody today, so the week is what it has: still the worst there is, said as such.
        if (worst is not null)
            parts.Add($"worst: {worst.ShortCode} {ShortTitle(worst.Title)}, "
                      + (worstDay > 0 ? $"{People(worstDay)} today" : $"{People(worstWeek)} this week")
                      + $", {Owner(worst, release)}");

        return new ReleaseTile
        {
            Release = release,
            Level = level,
            Reasons = reasons,
            CrashFree = rate,
            Baseline = baseline,
            CrashingPerDay = crashing,
            Worst = worst,
            WorstUsersToday = worstDay,
            WorstOwner = worst is null ? "" : Owner(worst, release),
            Line = string.Join(" · ", parts),
        };
    }

    /// <summary>
    /// What a crash is in a word or two: its exception type without namespace, e.g.
    /// "ArgumentException" for "System.ArgumentException: element does not belong…". The strip
    /// is read at a glance; the full title is on the crash's card and in the line's tooltip.
    /// </summary>
    /// <remarks>
    /// Only a title that starts with a type name is shortened to it. One that is a sentence, such
    /// as "Request to api.example.com timed out", is cut at a word instead, since its dots and
    /// colons are not a type's.
    /// </remarks>
    public static string ShortTitle(string title)
    {
        string head = title.Split(':', 2)[0].Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(head, @"^[A-Za-z_][\w]*(\.[A-Za-z_][\w]*)*$"))
        {
            int dot = head.LastIndexOf('.');
            return dot >= 0 ? head[(dot + 1)..] : head;
        }

        const int Room = 48;
        if (title.Length <= Room) return title;
        int cut = title.LastIndexOf(' ', Room);
        return title[..(cut > 0 ? cut : Room)] + "…";
    }

    /// <summary>The worst of several, green when there are none.</summary>
    public static HealthLevel Overall(IEnumerable<HealthLevel> levels) =>
        levels.DefaultIfEmpty(HealthLevel.Green).Max();

    /// <summary>
    /// Someone has it, its notes name the work, or it was muted: either way it is known about.
    /// A fix on the released branch that this build was made after, and that still crashes on it,
    /// did not fix it, so nobody is on it any more, whoever it is still assigned to. Muting is the
    /// one way to say otherwise.
    /// </summary>
    public static bool IsOwned(SentryIssueItem issue, CurrentRelease release)
    {
        if (issue.IsMuted) return true;
        if (issue.FixState == FixState.Released) return MergedAfterBuild(issue, release);
        return issue.IsAssigned || issue.FixState is FixState.InProgress or FixState.Blocked or FixState.FixedNotReleased;
    }

    /// <summary>
    /// The fix may have reached the released branch after the release was made, so the build
    /// people run may not have it, and still crashing there says nothing about the fix. A
    /// release whose date is unknown is given the benefit of the doubt the same way.
    /// </summary>
    private static bool MergedAfterBuild(SentryIssueItem issue, CurrentRelease release) =>
        issue.FixReleasedAt is not { } released || release.Created is not { } made || released > made - BuildLag;

    /// <summary>
    /// How long before Sentry made a release its build may have been cut. Sentry makes a release
    /// at its first event unless the build pipeline makes it, which can be days after the build
    /// after store review and a staged rollout. A fix is only taken to be in a build made at
    /// least this long after it reached the branch, so the gap reads amber, never wrongly red.
    /// </summary>
    public static readonly TimeSpan BuildLag = TimeSpan.FromDays(7);

    private static string Owner(SentryIssueItem issue, CurrentRelease release) => issue.FixState switch
    {
        FixState.Released when MergedAfterBuild(issue, release) && issue.Reference.PullRequestId is { } pr =>
            $"released in !{pr} after this build",
        FixState.Released => FixStates.Line(FixState.Released, issue.Reference, onCurrentRelease: true),
        FixState.FixedNotReleased or FixState.Released or FixState.Blocked => issue.FixLine,
        _ when issue.IsAssigned => $"assigned to {(issue.AssigneeIsTeam ? $"team {issue.AssigneeName}" : issue.AssigneeName)}",
        FixState.InProgress => issue.FixLine,
        _ when issue.IsMuted => "muted",
        _ when !issue.NotesRead => "notes not read yet",
        _ => "unowned",
    };

    private static string People(int n) => n == 1 ? "1 user" : $"{n.ToString("N0", English)} users";

    /// <summary>A change in share as percentage points with its direction, e.g. "↓0.2".</summary>
    private static string Arrow(double change) =>
        Math.Abs(change) < 0.0005 ? "=" : $"{(change < 0 ? "↓" : "↑")}{Points(Math.Abs(change))}";

    private static string Points(double share) => (Math.Abs(share) * 100).ToString("0.0", English);
}
