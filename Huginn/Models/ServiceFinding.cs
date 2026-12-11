using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Huginn.Models;

/// <summary>
/// One problem detected on one Application Insights resource, such as a failing route or a
/// dependency that has started erroring.
/// </summary>
public sealed partial class ServiceFinding : ObservableObject
{
    public FindingKind Kind { get; init; }

    /// <summary>The resource this was found on.</summary>
    public string ResourceName { get; init; } = "";

    public string AppId { get; init; } = "";

    /// <summary>ARM id of the resource, used to build the portal link.</summary>
    public string ResourceId { get; init; } = "";

    /// <summary>
    /// Opens the portal’s Logs view on the query that explains this finding, so the link lands
    /// on the stack rather than on a blade listing every operation the resource has.
    /// </summary>
    public string PortalUrl => PortalLink.ForLogs(ResourceId, PortalQuery, WindowMinutes);

    public bool HasPortalUrl => PortalUrl.Length > 0;

    /// <summary>What the finding is about: an operation name, or a dependency target.</summary>
    public string Subject { get; init; } = "";

    /// <summary>The measurement, e.g. "17% of 24 calls failed".</summary>
    public string Detail { get; init; } = "";

    /// <summary>
    /// What the measurement rests on, e.g. "15 recorded · at least 6 users · last failed 3h ago":
    /// how much was actually seen under sampling, who it hit and how recently. Empty when there
    /// is nothing to add.
    /// </summary>
    public string Context { get; init; } = "";

    public bool HasContext => Context.Length > 0;

    /// <summary>When it last failed or threw. Null where that is not known, as for a slow route.</summary>
    public DateTimeOffset? LastFailed { get; init; }

    /// <summary>
    /// The widest quiet stretch between its failures over the last 30 days, the current one
    /// left out. Null where fewer than two failing hours are known.
    /// </summary>
    public TimeSpan? LongestGap { get; set; }

    /// <summary>
    /// It has stopped failing, since the newest deploy or for a day and longer than its usual
    /// gaps, so it is folded away and left out of the server's health.
    /// </summary>
    public bool IsStopped { get; set; }

    /// <summary>Why it counts as stopped, e.g. "stopped: no failure since deploy/20261210-0900". Empty when not.</summary>
    public string StoppedReason { get; set; } = "";

    /// <summary>When it first failed within the window. Null where that is not known.</summary>
    public DateTimeOffset? FirstFailed { get; init; }

    /// <summary>
    /// Failed calls in the day before the newest deploy. Zero says the failure is new since it,
    /// whatever window the finding was measured over. Null where it was not asked.
    /// </summary>
    public long? FailedBeforeDeploy { get; set; }

    /// <summary>Failed calls the caller gave up on, by a result code that says so, e.g. 499.</summary>
    public long FailedCallerGaveUp { get; init; }

    /// <summary>Failed calls that recorded the calling app's version.</summary>
    public long FailedWithAppVersion { get; init; }

    /// <summary>Failed calls from an app on a current release.</summary>
    public long FailedOnCurrentAppVersions { get; init; }

    /// <summary>The platforms the failing calls came from, e.g. "iOS, Android". Empty when not known.</summary>
    public string FailingPlatforms { get; init; } = "";

    /// <summary>
    /// The audience was measured, which a query without the columns does not do. Dependency and
    /// exception findings never are.
    /// </summary>
    public bool HasAudience { get; init; }

    /// <summary>Every failure was the caller giving up, which is the client's doing rather than the server's.</summary>
    public bool IsCallerGaveUp => HasAudience && FailedCallerGaveUp > 0 && FailedCallerGaveUp >= Failed;

    /// <summary>The current app versions were known when it was measured, so a version can be called old at all.</summary>
    public bool CurrentVersionsKnown { get; init; }

    /// <summary>
    /// Share of failures that must name their app version before the route is called old
    /// installs only. Calls without one are unknown rather than old, so they must be a small
    /// remainder for "only" to be true.
    /// </summary>
    public const double VersionedShare = 0.9;

    /// <summary>
    /// Nearly every failing call names its app version, and none of them is a current release:
    /// only old installs call it this way.
    /// </summary>
    public bool IsOldInstallsOnly =>
        HasAudience && CurrentVersionsKnown && Failed > 0
        && FailedOnCurrentAppVersions == 0 && FailedWithAppVersion >= Failed * VersionedShare;

    /// <summary>Failed calls in the window, the count the audience is measured against.</summary>
    public long Failed { get; init; }

    /// <summary>
    /// Who it fails for, e.g. "120 failed on current app versions · iOS, Android". A missing app
    /// version is unknown rather than old: calls that are not the app's carry none either.
    /// </summary>
    public string Audience
    {
        get
        {
            if (!HasAudience) return "";
            var english = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            string who = FailedWithAppVersion == 0 ? "app version unknown"
                : !CurrentVersionsKnown ? "current app versions unknown"
                : FailedOnCurrentAppVersions > 0 ? $"{FailedOnCurrentAppVersions.ToString("N0", english)} failed on current app versions"
                : IsOldInstallsOnly ? "old app versions only"
                : $"{FailedWithAppVersion.ToString("N0", english)} from old app versions, the rest unknown";
            if (IsCallerGaveUp) who = "every failure is the caller giving up";
            return FailingPlatforms.Length > 0 ? $"{who} · {FailingPlatforms}" : who;
        }
    }

    public bool HasAudienceLine => Audience.Length > 0;

    /// <summary>
    /// The number the rule tripped on, used to tell whether a muted finding has since worsened.
    /// </summary>
    public double Magnitude { get; init; }

    /// <summary>How much traffic this is about, for weighing what an ignore rule would hide.</summary>
    public long Calls { get; init; }

    /// <summary>
    /// The role filter of the resource it was found on, empty when every role counts, so the
    /// queries that explain it look at the same service it was found in.
    /// </summary>
    public string RoleClause { get; init; } = "";

    /// <summary>The window the rule looked at, so the finding can reproduce itself.</summary>
    public int WindowMinutes { get; init; }

    /// <summary>The query that would show exactly what Huginn saw.</summary>
    public string EvidenceQuery => FindingQuery.Evidence(this);

    /// <summary>The query a person wants when they open this in the portal.</summary>
    public string PortalQuery => FindingQuery.Portal(this);

    /// <summary>
    /// Stable across polls so a finding can be muted or dismissed and still be recognized next
    /// time. Deliberately excludes the measurement, which moves every poll.
    /// </summary>
    public string Id => IdFor(AppId, Kind, Subject);

    /// <summary>
    /// A route is named by its key rather than by the spelling shown, which is whichever its
    /// requests were recorded under most and can change from one poll to the next.
    /// </summary>
    public static string IdFor(string appId, FindingKind kind, string subject) =>
        kind is FindingKind.FailureRate or FindingKind.Latency
            ? $"{appId}|{kind}|{RouteName.KeyOfTemplate(subject)}"
            : $"{appId}|{kind}|{subject}";

    /// <summary>
    /// A saved id in the form <see cref="Id"/> takes now, so what was muted or raised under an
    /// earlier form still applies. An id that does not parse is kept as it is.
    /// </summary>
    public static string CurrentId(string saved)
    {
        string[] parts = saved.Split('|', 3);
        return parts.Length == 3 && Enum.TryParse(parts[1], out FindingKind kind)
            ? IdFor(parts[0], kind, parts[2])
            : saved;
    }

    /// <summary>
    /// How loudly this kind of problem asks to be dealt with, highest first. Needed because
    /// <see cref="Magnitude"/> carries a different unit per kind, a percentage for a failure
    /// rate, milliseconds for latency and a count for a dependency or an exception, so ordering
    /// on it alone ranks a slow route above one failing every call.
    /// </summary>
    public int Severity => Kind switch
    {
        // Not answering, or answering wrongly, beats answering slowly.
        FindingKind.FailureRate => 5,
        FindingKind.NoTraffic => 4,
        FindingKind.Dependency => 3,
        FindingKind.Exception => 2,
        FindingKind.Latency => 1,
        _ => 0,
    };

    /// <summary>Sparkline of this measurement over the window, as block characters.</summary>
    public string Spark { get; set; } = "";

    /// <summary>
    /// The measurement behind <see cref="Spark"/>, oldest first. Kept because a reader that is
    /// not a person wants the numbers rather than the picture.
    /// </summary>
    public IReadOnlyList<double> SeriesValues { get; set; } = [];

    /// <summary>Whether it is new, as a phrase: "stepped up 35m ago", "steady all window".</summary>
    public string TrendVerdict { get; set; } = "";

    public bool HasTrend => Spark.Length > 0;

    /// <summary>Raised and not yet dismissed, so it stays at the top of its section.</summary>
    public bool IsFlagged { get; set; }

    public string FlagReason { get; set; } = "";

    public bool HasFlagReason => FlagReason.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MuteLabel))]
    [NotifyPropertyChangedFor(nameof(MuteIcon))]
    [NotifyPropertyChangedFor(nameof(MuteTooltip))]
    [NotifyPropertyChangedFor(nameof(CardOpacity))]
    private bool _isMuted;

    /// <summary>Magnitude when it was muted, so the card can show what it has grown from.</summary>
    public double MutedAtMagnitude { get; set; }

    public string MuteLabel => IsMuted ? "Unmute" : "Mute";

    /// <summary>The label as a glyph. Card rows are narrow, and the tooltip carries the words.</summary>
    public string MuteIcon => IsMuted ? "🔊" : "🔇";

    public string MuteTooltip => IsMuted
        ? "Unmute, so this finding is listed and alerts normally again"
        : "Mute at its current level. It comes back if it gets substantially worse.";

    public double CardOpacity => IsMuted ? 0.55 : 1.0;

    public string KindIcon => Kind switch
    {
        FindingKind.FailureRate => "❌",
        FindingKind.Latency => "🐌",
        FindingKind.Dependency => "🔌",
        FindingKind.NoTraffic => "🕳",
        FindingKind.Exception => "💥",
        _ => "❓",
    };

    public string KindLabel => Kind switch
    {
        FindingKind.FailureRate => "failing",
        FindingKind.Latency => "slow",
        FindingKind.Dependency => "dependency",
        FindingKind.NoTraffic => "no traffic",
        FindingKind.Exception => "throwing",
        _ => "",
    };
}
