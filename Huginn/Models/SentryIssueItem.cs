using System;
using System.Collections.Generic;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Huginn.Services;

namespace Huginn.Models;

/// <summary>One Sentry issue, as shown in the list and in notifications.</summary>
public sealed partial class SentryIssueItem : ObservableObject
{
    public string Id { get; init; } = "";

    /// <summary>
    /// A shallow copy, for handing to a reader while the original is still being filled in. It
    /// has no subscribers, since nothing has bound to it yet.
    /// </summary>
    public SentryIssueItem Copy() => (SentryIssueItem)MemberwiseClone();

    /// <summary>Human readable identifier, of the form PROJECT-SLUG-4T4.</summary>
    public string ShortId { get; init; } = "";

    /// <summary>
    /// The short id without its project prefix, e.g. "4T4". The prefix only repeats the project,
    /// which the user picked and which is shown separately when it is ambiguous.
    /// </summary>
    public string ShortCode
    {
        get
        {
            string prefix = ProjectSlug.Replace('-', ' ').ToUpperInvariant().Replace(' ', '-') + "-";
            return ShortId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? ShortId[prefix.Length..]
                : ShortId;
        }
    }

    /// <summary>The one-line detail under the title, with redundant parts left out.</summary>
    public string Subtitle
    {
        get
        {
            List<string> parts = [ShortCode, Reach, RecentReach];
            if (Age.Length > 0) parts.Add(Age == "just now" ? "seen just now" : $"seen {Age} ago");
            return string.Join(" · ", parts);
        }
    }

    public string Title { get; init; } = "";

    /// <summary>Where it happened, often the failing request or frame.</summary>
    public string Culprit { get; init; } = "";

    public string Level { get; init; } = "";

    /// <summary>
    /// Fatal or error. A warning or info issue is a report the app chose to send, which is worth
    /// seeing but is not a crash, so it is listed apart and never ranked against one.
    /// </summary>
    public bool IsCrash => Level is "fatal" or "error" or "";

    public string ProjectSlug { get; init; } = "";

    /// <summary>
    /// The window <see cref="RecentEventCount"/> and <see cref="RecentUserCount"/> cover, and the
    /// one an issue must have been seen in to be listed at all. In Sentry's own period notation.
    /// </summary>
    public const string RecentWindow = "14d";

    /// <summary>Every event since Sentry first saw the issue, as Sentry itself shows it.</summary>
    public int EventCount { get; init; }

    /// <summary>Everyone the issue has ever reached, which is what ranks the list.</summary>
    public int UserCount { get; init; }

    /// <summary>Events within <see cref="RecentWindow"/>.</summary>
    public int RecentEventCount { get; init; }

    /// <summary>People reached within <see cref="RecentWindow"/>, which says whether it is still going.</summary>
    public int RecentUserCount { get; init; }

    /// <summary>Sentry's id of whoever the issue is assigned to, a user or a team. Empty when nobody.</summary>
    public string AssigneeId { get; init; } = "";

    public string AssigneeName { get; init; } = "";

    public bool AssigneeIsTeam { get; init; }

    public bool IsAssigned => AssigneeId.Length > 0;

    /// <summary>
    /// Assigned to someone, whoever it is, so it leaves the lists of what to pick up and waits with
    /// the muted ones, returning as an alert if it regresses or its recent reach doubles. Not when
    /// its released fix is shown not to have fixed it: then nobody is on it, whoever it is
    /// assigned to, as the health strip judges it too.
    /// </summary>
    public bool IsSetAside => IsAssigned && !IsFixDisproved;

    /// <summary>
    /// Its fix is released, reached the branch at least <see cref="HealthJudge.BuildLag"/> before
    /// the newest build it is on was made, and it still happens there.
    /// </summary>
    public bool IsFixDisproved => FixState == FixState.Released && IsOnCurrentRelease && FixPredatesBuild;

    /// <summary>The fix reached the released branch long enough before the newest build it is on to be in it.</summary>
    private bool FixPredatesBuild => FixReleasedAt is { } released && NewestBuildMadeAt is { } built
                                     && released <= built - HealthJudge.BuildLag;

    /// <summary>Who has it, and for one set aside, what brings it back. Empty when unassigned.</summary>
    public string AssignedLine
    {
        get
        {
            if (!IsAssigned) return "";
            string who = AssigneeIsTeam ? $"team {AssigneeName}" : AssigneeName;
            return IsSetAside
                ? $"assigned to {who} · back if its {RecentWindow.TrimEnd('d')}-day reach doubles or it regresses"
                : $"assigned to {who}";
        }
    }

    public bool HasAssignedLine => AssignedLine.Length > 0;

    /// <summary>When Sentry first saw the issue, not when it first appeared in the window.</summary>
    public DateTimeOffset FirstSeen { get; init; }

    public DateTimeOffset LastSeen { get; init; }

    public string Permalink { get; init; } = "";

    /// <summary>Sentry has seen this issue return after it was resolved.</summary>
    public bool IsRegression { get; init; }

    /// <summary>App version this issue was first seen in, empty until it has been looked up.</summary>
    public string FirstReleaseVersion { get; set; } = "";

    /// <summary>Newest app version this issue has been seen in. The first thing triage asks.</summary>
    public string LastReleaseVersion { get; set; } = "";

    /// <summary>The pull request and work item its notes name. None until the detail has been read.</summary>
    public WorkReference Reference { get; set; } = WorkReference.None;

    /// <summary>
    /// Its notes have been read, now or earlier. Until then nothing says nobody is on it, only that
    /// Huginn has not looked yet.
    /// </summary>
    public bool NotesRead { get; set; }

    /// <summary>
    /// When Huginn first saw its fix on the branch releases ship from. Null until it has. Later
    /// than the fix truly got there, never earlier, so a build compared against it is only ever
    /// wrongly thought to lack the fix, which keeps it amber rather than wrongly red.
    /// </summary>
    public DateTimeOffset? FixReleasedAt { get; set; }

    /// <summary>Where its fix stands. Unowned until settled from the assignee, notes and pull request.</summary>
    public FixState FixState { get; set; }

    /// <summary>The fix state as the card says it, e.g. "fixed in !4321, not released yet". Empty when unowned.</summary>
    public string FixLine => FixStates.Line(FixState, Reference, IsOnCurrentRelease, NextCut,
        waitingForBuild: !FixPredatesBuild);

    /// <summary>
    /// When the newest current release it is on was made. A fix that reached the released branch
    /// after it cannot be in any build it is crashing on. Null when not known.
    /// </summary>
    public DateTimeOffset? NewestBuildMadeAt { get; set; }

    /// <summary>When the next release is cut, so a fix waiting on one can say when. Null when no cut day is set.</summary>
    public DateOnly? NextCut { get; set; }

    public bool HasFixLine => FixLine.Length > 0;

    /// <summary>
    /// An older unresolved issue in its project with the same title that someone is on, which
    /// Sentry may have split this one from. Null when there is none.
    /// </summary>
    public SentryIssueItem? SameAs { get; set; }

    /// <summary>The older issue and where its fix stands, e.g. "same crash as A07? fixed in !4317, not released yet".</summary>
    public string SameAsLine => SameAs is null ? ""
        : SameAs.HasFixLine ? $"same crash as {SameAs.ShortCode}? {SameAs.FixLine}"
        : $"same crash as {SameAs.ShortCode}?";

    public bool HasSameAsLine => SameAsLine.Length > 0;

    /// <summary>Versions affected, collapsed to one when it is only ever been seen in one.</summary>
    public string ReleaseSummary => (FirstReleaseVersion, LastReleaseVersion) switch
    {
        ("", "") => "",
        ("", var last) => $"in {last}",
        (var first, "") => $"in {first}",
        (var first, var last) when first == last => $"in {first}",
        (var first, var last) => $"{first} → {last}",
    };

    public bool HasRelease => !string.IsNullOrEmpty(ReleaseSummary);

    /// <summary>
    /// Every platform of its project has a known current release, and its reach there was read,
    /// so <see cref="IsOnCurrentRelease"/> means something. False leaves the issue where its
    /// overall reach puts it rather than sinking it on missing data.
    /// </summary>
    public bool IsReleaseJudged { get; set; }

    /// <summary>Seen on the newest release of any platform within the last week.</summary>
    public bool IsOnCurrentRelease => CurrentReleaseUsers7d > 0;

    /// <summary>Judged against the current releases and found on none of them: only older installs have it.</summary>
    public bool IsOldInstallsOnly => IsReleaseJudged && !IsOnCurrentRelease;

    /// <summary>
    /// Where it stands against the shipped app, e.g. "on iOS 4.12.1: 38 users today, 38 this
    /// week" or "only on older releases this week". Empty when it could not be judged.
    /// </summary>
    public string CurrentReleaseLine => !IsReleaseJudged ? ""
        : IsOnCurrentRelease
            ? $"on {CurrentReleasesHit}: {People(CurrentReleaseUsers24h)} today, {CurrentReleaseUsers7d.ToString("N0", English)} this week"
            : "only on older releases this week";

    public bool HasCurrentReleaseLine => CurrentReleaseLine.Length > 0;

    private static string People(int n) => n == 1 ? "1 user" : $"{n.ToString("N0", English)} users";

    /// <summary>
    /// People a day, which "now" ranks by first: on the current releases today when it was judged
    /// against them, otherwise the fortnight's people spread over its days, the nearest it has
    /// to today. An issue that could not be judged keeps a place by its own reach rather than
    /// sinking below every judged one.
    /// </summary>
    public int NowDailyReach => IsReleaseJudged ? CurrentReleaseUsers24h : (RecentUserCount + 13) / 14;

    /// <summary>People a week, which breaks a tie in <see cref="NowDailyReach"/>, judged or estimated the same way.</summary>
    public int NowWeeklyReach => IsReleaseJudged ? CurrentReleaseUsers7d : (RecentUserCount + 1) / 2;

    /// <summary>People it reached on the current releases in the last 24 hours.</summary>
    public int CurrentReleaseUsers24h { get; set; }

    /// <summary>People it reached on the current releases in the last 7 days.</summary>
    public int CurrentReleaseUsers7d { get; set; }

    /// <summary>People it reached on each current release it has been seen on, by <see cref="CurrentRelease.Key"/>.</summary>
    public IReadOnlyDictionary<string, (int Day, int Week)> ReachByRelease { get; set; } =
        new Dictionary<string, (int Day, int Week)>();

    /// <summary>The current releases it has been seen on, e.g. "iOS 4.12.1, Android 4.12.0".</summary>
    public string CurrentReleasesHit { get; set; } = "";

    /// <summary>Events per bucket over the last 24 hours, oldest first.</summary>
    public IReadOnlyList<double> EventSeries { get; init; } = [];

    /// <summary>How long one entry in <see cref="EventSeries"/> covers.</summary>
    public int SeriesBucketMinutes { get; init; }

    /// <summary>Sparkline of the event counts, as block characters.</summary>
    public string Spark => Trend.Spark(EventSeries);

    /// <summary>The shape in a phrase: "constant", "one burst 3h ago", "easing off".</summary>
    public string TrendVerdict => Trend.DescribeCounts(EventSeries, SeriesBucketMinutes);

    /// <summary>
    /// Only once there is enough volume to say something. A series of one event renders as a flat
    /// line with a single blip, which reads as a stray underline rather than as a shape.
    /// </summary>
    public bool HasTrend => TrendVerdict.Length > 0;

    /// <summary>
    /// Huginn raised this and the user has not dismissed it, so it stays at the top of the list.
    /// </summary>
    public bool IsFlagged { get; set; }

    /// <summary>Why it was raised: "new", "regressed" or "worse".</summary>
    public string FlagReason { get; set; } = "";

    /// <summary>Dismiss clears a stored alert, so there is something to dismiss only while raised.</summary>
    public bool CanDismiss { get; private set; }

    /// <summary>
    /// Settles the raised state from the stored alert. Both the poll and a repaint after a mute go
    /// through here, so they cannot disagree about what is raised.
    /// </summary>
    public void ApplyRaise(bool alerted, string alertReason)
    {
        CanDismiss = alerted;
        IsFlagged = alerted;
        FlagReason = alerted ? alertReason : "";
    }

    public bool HasFlagReason => FlagReason.Length > 0;

    /// <summary>
    /// People reached in <see cref="RecentWindow"/> when it was muted, so the card can show what
    /// it has grown from.
    /// </summary>
    public int MutedAtUserCount { get; set; }

    /// <summary>User has acknowledged it, so it stays listed but leaves the badge.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MuteTooltip))]
    [NotifyPropertyChangedFor(nameof(MuteLabel))]
    [NotifyPropertyChangedFor(nameof(MuteIcon))]
    [NotifyPropertyChangedFor(nameof(CardOpacity))]
    private bool _isMuted;

    public string MuteTooltip => IsMuted
        ? "Unmute, so this issue is listed and alerts normally again"
        : $"Mute at its current size. It comes back if it regresses or its reach in {RecentWindow} roughly doubles.";

    public string MuteLabel => IsMuted ? "Unmute" : "Mute";

    /// <summary>The label as a glyph. Card rows are narrow, and the tooltip carries the words.</summary>
    public string MuteIcon => IsMuted ? "🔊" : "🔇";

    /// <summary>Muted issues sit in the same list, told apart by being visibly quieter.</summary>
    public double CardOpacity => IsMuted ? 0.55 : 1.0;

    public string LevelIcon => Level switch
    {
        "fatal" => "💀",
        "error" => "❌",
        "warning" => "⚠️",
        "info" => "ℹ️",
        _ => "❓",
    };

    /// <summary>
    /// Everyone reached and since when, e.g. "1,353 users since Apr 14". A crash that has been
    /// around for months reads very differently from one that appeared this morning.
    /// </summary>
    public string Reach
    {
        get
        {
            string users = UserCount == 1 ? "1 user" : $"{UserCount.ToString("N0", English)} users";
            return FirstSeen == DateTimeOffset.MinValue ? users : $"{users} since {Day(FirstSeen)}";
        }
    }

    /// <summary>People reached lately, e.g. "40 in 14d".</summary>
    public string RecentReach => $"{RecentUserCount.ToString("N0", English)} in {RecentWindow}";

    /// <summary>Reach in full, for a notification, which has room the card does not.</summary>
    public string Impact =>
        $"{Reach}, {RecentReach} · {EventCount.ToString("N0", English)} events";

    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    /// <summary>A date as en-US writes it, with the year only when it is not this one.</summary>
    private static string Day(DateTimeOffset at)
    {
        DateTime local = at.ToLocalTime().DateTime;
        return local.Year == DateTime.Now.Year
            ? local.ToString("MMM d", English)
            : local.ToString("MMM d, yyyy", English);
    }

    /// <summary>How long ago it last happened, which says whether it is still going.</summary>
    public string Age => LastSeen == DateTimeOffset.MinValue ? "" : Elapsed(LastSeen);

    private static string Elapsed(DateTimeOffset since)
    {
        TimeSpan span = DateTimeOffset.UtcNow - since;
        if (span.TotalDays >= 365) return $"{(int)(span.TotalDays / 365)}y";
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h";
        if (span.TotalMinutes >= 1) return $"{(int)span.TotalMinutes}m";
        return "just now";
    }
}
