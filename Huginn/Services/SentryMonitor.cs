using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>
/// Monitors Sentry for unresolved issues, raising the ones that are new or have come back.
/// Uses baseline tracking so the first poll does not announce the whole existing backlog.
/// </summary>
public sealed class SentryMonitor
{
    /// <summary>Cached releases and note references per issue, with the time they were read.</summary>
    private readonly Dictionary<string, (DateTimeOffset Read, string First, string Last, WorkReference Reference)> _releases = [];

    /// <summary>
    /// Ceiling on release lookups per poll. Each one is its own request, so a large backlog fills
    /// in over several polls rather than firing a burst at the API.
    /// </summary>
    private const int MaxReleaseLookupsPerPoll = 25;

    /// <summary>
    /// How long a release reading stays good. Keying this on the issue last-seen time instead
    /// would re-read the busiest issues on every single poll, which is both the most wasteful and
    /// the most rate-limited thing to do. The set of versions an issue appears in barely moves.
    /// </summary>
    private static readonly TimeSpan ReleaseCacheLifetime = TimeSpan.FromHours(1);

    /// <summary>
    /// How long the reading of a crash that could turn the strip red stays good, so a note
    /// naming its fix shows within a poll or two rather than an hour.
    /// </summary>
    private static readonly TimeSpan PressingCacheLifetime = TimeSpan.FromMinutes(10);

    private static void Restore(SentryIssueItem issue, (DateTimeOffset Read, string First, string Last, WorkReference Reference) cached)
    {
        issue.FirstReleaseVersion = cached.First;
        issue.LastReleaseVersion = cached.Last;
        issue.Reference = cached.Reference;
        issue.NotesRead = true;
    }

    /// <summary>
    /// How far before the last check an issue may have been first seen and still count as new.
    /// Sentry can list an issue a little after its first event, so one that was not yet listed
    /// when Huginn last looked must not be missed for having been first seen just before it.
    /// </summary>
    private static readonly TimeSpan NewSlack = TimeSpan.FromHours(1);

    /// <summary>
    /// Age past which an issue is no longer called new, however long the alert has gone unread.
    /// The listing window, so the label never contradicts the date on the card.
    /// </summary>
    private static readonly TimeSpan NewFor = TimeSpan.FromDays(14);

    /// <param name="IsComplete">
    /// False when there were more issues than one poll reads, so the list is not everything.
    /// </param>
    public record SentrySnapshot(
        List<SentryIssueItem> Issues,
        List<SentryIssueItem> NewIssues,
        List<SentryIssueItem> Regressions,
        List<SentryIssueItem> Escalations,
        bool IsComplete);

    public async Task<SentrySnapshot> PollAsync(
        SentryApiClient client, AppSettings settings, CancellationToken ct)
    {
        (List<SentryIssueItem> issues, bool complete) = await client.GetIssuesAsync(
            settings.SentryOrganization, settings.WatchedSentryProjects, ct);

        return Evaluate(issues, settings, DateTimeOffset.UtcNow, complete);
    }

    /// <summary>Decides what a poll's issues raise, and in what order they are listed.</summary>
    public SentrySnapshot Evaluate(
        List<SentryIssueItem> issues, AppSettings settings, DateTimeOffset now, bool isComplete = true)
    {
        List<SentryIssueItem> newIssues = [];
        List<SentryIssueItem> regressions = [];
        List<SentryIssueItem> escalations = [];

        // Null on the very first poll, and on the first one after the check time was kept, so
        // both take a baseline rather than announcing a backlog.
        DateTimeOffset? lastChecked = settings.SentryCheckedAt;

        foreach (SentryIssueItem issue in issues)
        {
            // A mute measured over another window cannot be compared with these counts, so it is
            // measured again at its current size rather than lifted for a change of units.
            if (settings.IsSentryMuteMeasuredElsewhere(issue.Id) && !issue.IsRegression)
                settings.MuteSentryIssue(issue.Id, issue.RecentUserCount, issue.RecentEventCount);

            // A muted issue that has returned or whose recent reach roughly doubled stops being
            // muted, so an unfixable crash goes quiet without going silent for good. Recent
            // rather than lifetime reach, which only ever grows and would double eventually
            // without anything getting worse.
            if (settings.HasOutgrownMute(
                    issue.Id, issue.RecentUserCount, issue.RecentEventCount, issue.IsRegression))
            {
                settings.UnmuteSentryIssue(issue.Id);
                if (lastChecked is not null) escalations.Add(issue);
            }

            if (settings.MutedSentryIssues.TryGetValue(issue.Id, out var muted))
                issue.MutedAtUserCount = muted.UserCount;

            // A crash someone has taken leaves the lists of what to pick up, the way a mute does,
            // and comes back the same way. Whoever has it, the user included.
            issue.IsSetAside = issue.IsAssigned;

            if (issue.IsSetAside && !settings.IsSentryIssueMuted(issue.Id)
                && settings.RecordAssigned(issue.Id, issue.RecentUserCount, issue.RecentEventCount)
                && lastChecked is not null)
            {
                escalations.Add(issue);
            }
        }

        if (isComplete)
            settings.PruneAssigned([.. issues.Where(i => i.IsSetAside).Select(i => i.Id)]);

        HashSet<string> known = [.. settings.KnownSentryIssues];
        HashSet<string> knownRegressions = [.. settings.KnownSentryRegressions];

        foreach (SentryIssueItem issue in issues)
        {
            if (lastChecked is null)
            {
                if (issue.IsRegression) knownRegressions.Add(issue.Id);
                continue;
            }

            // New means Sentry first saw it since Huginn last looked. Being absent from the last
            // poll is not enough: an issue that went quiet for a while and came back is still as
            // old as it was.
            if (!known.Contains(issue.Id) && issue.FirstSeen >= lastChecked.Value - NewSlack)
            {
                // A muted issue cannot also be new, so no mute check is needed here.
                newIssues.Add(issue);
            }
            else if (issue.IsRegression && knownRegressions.Add(issue.Id))
            {
                // Sentry has marked it as returned since it was last raised as such.
                regressions.Add(issue);
            }
        }

        // An issue that stops being a regression can regress again later. Only a complete list
        // can say it has stopped, though: one cut short is missing issues, not their state.
        if (isComplete)
            knownRegressions.IntersectWith(issues.Where(i => i.IsRegression).Select(i => i.Id));

        settings.SetSentryBaseline(issues.Select(i => i.Id), knownRegressions, now);

        // Anything raised stays raised until the user dismisses it, so the flag is persisted
        // rather than held for the lifetime of the process.
        foreach (SentryIssueItem issue in newIssues) settings.FlagSentryIssue(issue.Id, "new");
        foreach (SentryIssueItem issue in regressions) settings.FlagSentryIssue(issue.Id, "regressed");
        foreach (SentryIssueItem issue in escalations) settings.FlagSentryIssue(issue.Id, "worse");

        // The new label says how old an issue is, so it comes down once that stops being true,
        // read or not. The issue itself stays listed by its reach.
        foreach (SentryIssueItem issue in issues)
        {
            if (settings.GetSentryFlagReason(issue.Id) == "new" && now - issue.FirstSeen > NewFor)
                settings.DismissSentryIssue(issue.Id);
        }

        if (isComplete) settings.PruneSentryFlags([.. issues.Select(i => i.Id)]);

        // Only a change raises an issue. Size is a ranking, shown as the top of the list, so it
        // cannot be swamped by one huge issue setting a bar nothing else reaches.
        foreach (SentryIssueItem issue in issues)
            issue.ApplyRaise(settings.IsSentryIssueFlagged(issue.Id), settings.GetSentryFlagReason(issue.Id));

        List<SentryIssueItem> ranked = [.. Ranked(issues, allTime: false)];
        issues.Clear();
        issues.AddRange(ranked);

        // An issue worth alerting on is worth an up-to-date version, since that is the first
        // thing asked of the alert.
        foreach (SentryIssueItem issue in newIssues.Concat(regressions).Concat(escalations))
            _releases.Remove(issue.Id);

        return new SentrySnapshot(issues, newIssues, regressions, escalations, isComplete);
    }

    /// <summary>
    /// Fills in the app versions each issue has been seen in, one request per issue against a
    /// throttled endpoint. Kept out of the poll itself so the list can be shown first.
    /// </summary>
    public async Task EnrichReleasesAsync(
        SentryApiClient client, string organizationSlug, List<SentryIssueItem> issues, CancellationToken ct)
    {
        int looked = 0;

        DateTimeOffset now = DateTimeOffset.UtcNow;

        // A crash on a current release that nobody is assigned could turn the strip red, and a
        // note naming its fix is what keeps it amber, so those are read first and kept fresher.
        static bool Pressing(SentryIssueItem i) => i.IsCrash && i.IsOnCurrentRelease && !i.IsAssigned;

        foreach (SentryIssueItem issue in issues.OrderByDescending(Pressing))
        {
            TimeSpan lifetime = Pressing(issue) ? PressingCacheLifetime : ReleaseCacheLifetime;
            if (_releases.TryGetValue(issue.Id, out var cached)
                && now - cached.Read < lifetime)
            {
                issue.FirstReleaseVersion = cached.First;
                issue.LastReleaseVersion = cached.Last;
                issue.Reference = cached.Reference;
                issue.NotesRead = true;
                continue;
            }

            // Over the ceiling, a stale reading is better than none: a note read an hour ago
            // still names the fix.
            if (looked >= MaxReleaseLookupsPerPoll)
            {
                if (_releases.TryGetValue(issue.Id, out var stale)) Restore(issue, stale);
                continue;
            }
            looked++;

            try
            {
                (string first, string last, WorkReference reference) = await client.GetIssueReleasesAsync(
                    organizationSlug, issue.Id, ct);
                issue.FirstReleaseVersion = first;
                issue.LastReleaseVersion = last;
                issue.Reference = reference;
                issue.NotesRead = true;
                _releases[issue.Id] = (now, first, last, reference);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A missing version is worth carrying on without; the issue itself still matters.
                // The last reading stands in, so a failed read does not forget the fix its notes name.
                Log.Error($"Could not read releases for Sentry issue {issue.Id}: {ex.Message}");
                if (_releases.TryGetValue(issue.Id, out var stale)) Restore(issue, stale);
            }
        }
    }

    /// <summary>
    /// How old an app's newest release may be before the app counts as retired. An app that has
    /// shipped nothing for this long and still reports is an old install of something replaced,
    /// whose release would otherwise be called current.
    /// </summary>
    public static readonly TimeSpan RetiredAfter = TimeSpan.FromDays(90);

    /// <summary>Share of an app's people on a platform a release needs this week to count as current.</summary>
    public const double CurrentShare = 0.01;

    /// <summary>
    /// The newest release per app and platform, leaving out apps whose newest release was made
    /// longer than <see cref="RetiredAfter"/> ago. A release whose date is not known is kept.
    /// </summary>
    public static List<CurrentRelease> PickCurrentReleases(
        IReadOnlyCollection<ReleaseRow> rows, IReadOnlyDictionary<string, DateTimeOffset> created, DateTimeOffset now)
    {
        HashSet<(string, string, string)> retired =
        [
            .. PickCurrentReleases(rows)
                .Where(c => created.TryGetValue(c.Release, out DateTimeOffset at) && now - at > RetiredAfter)
                .Select(c => (c.Project.ToLowerInvariant(), c.Package, c.Platform)),
        ];

        return PickCurrentReleases(rows.Where(r =>
            !retired.Contains((r.Project.ToLowerInvariant(), SentryRelease.Parse(r.Release).Package, r.Platform))));
    }

    /// <summary>
    /// The newest release per app and platform. Newest rather than most used: the release most
    /// people are still on is last week's, and a crash that only happens there is one the
    /// shipped app may no longer have.
    /// </summary>
    public static List<CurrentRelease> PickCurrentReleases(IEnumerable<ReleaseRow> rows)
    {
        List<(ReleaseRow Row, SentryRelease Release, string Previous)> newest =
        [
            .. rows
                .Select(r => (Row: r, Release: SentryRelease.Parse(r.Release)))
                .GroupBy(x => (x.Row.Project.ToLowerInvariant(), x.Release.Package, x.Row.Platform))
                .Select(g =>
                {
                    var ordered = g.OrderByDescending(x => x.Release).ToList();

                    // A build only testers run, a beta or a developer's, reports too, and is
                    // usually the newest. The shipped app is the newest with a real share of
                    // the people; a release just starting its rollout reaches that within hours.
                    int total = ordered.Sum(x => x.Row.Users);
                    int least = Math.Max(1, (int)Math.Ceiling(total * CurrentShare));
                    var top = ordered.FirstOrDefault(x => x.Row.Users >= least);
                    if (top.Row is null) top = ordered[0];

                    // Another build of the same version is the same release to its users.
                    string previous = ordered
                        .FirstOrDefault(x => SentryRelease.Parse(x.Row.Release) is var p
                                             && p.Version != top.Release.Version
                                             && p.CompareTo(top.Release) < 0)
                        .Row?.Release ?? "";
                    return (top.Row, top.Release, previous);
                }),
        ];

        HashSet<string> shared =
        [
            .. newest.GroupBy(x => x.Row.Project.ToLowerInvariant())
                .Where(g => g.Select(x => x.Release.Package).Distinct().Count() > 1)
                .Select(g => g.Key),
        ];

        return
        [
            .. newest
                .Select(x => new CurrentRelease(
                    x.Row.Project, x.Release.Package, x.Row.Platform, x.Row.Release, x.Release.Version,
                    x.Row.Users, shared.Contains(x.Row.Project.ToLowerInvariant()), x.Previous))
                .OrderBy(c => c.Project, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Package, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Platform, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>How long the current releases and their reach stay good before they are read again.</summary>
    /// <remarks>
    /// A few requests a refresh: the release rows, each candidate's date, a day and a week per
    /// current release, and their sessions. A release
    /// changes about weekly and the day count is a rate, so a quarter of an hour loses nothing.
    /// </remarks>
    private static readonly TimeSpan CurrentReleaseLifetime = TimeSpan.FromMinutes(15);

    private DateTimeOffset _currentReadAt = DateTimeOffset.MinValue;
    private List<CurrentRelease> _current = [];
    private Dictionary<string, ReleaseReach> _reach = [];
    private Dictionary<string, ReleaseHealth> _health = [];
    private Dictionary<string, ReleaseHealth> _toDate = [];
    private Dictionary<string, ReleaseHealth> _previousAtSameAge = [];

    // What the window and agents read, swapped in by Publish together with the issues the
    // reading was applied to, so nothing judges new releases against the previous poll's issues.
    private IReadOnlyList<CurrentRelease> _publishedCurrent = [];
    private IReadOnlyDictionary<string, ReleaseHealth> _publishedHealth = new Dictionary<string, ReleaseHealth>();
    private IReadOnlyDictionary<string, ReleaseHealth> _publishedToDate = new Dictionary<string, ReleaseHealth>();
    private IReadOnlyDictionary<string, ReleaseHealth> _publishedPrevious = new Dictionary<string, ReleaseHealth>();

    /// <summary>Makes the last reading what <see cref="CurrentReleases"/> and the health readings return.</summary>
    public void PublishCurrentReleases()
    {
        _publishedCurrent = _current;
        _publishedHealth = _health;
        _publishedToDate = _toDate;
        _publishedPrevious = _previousAtSameAge;
    }

    /// <summary>Sessions on each current release since it was made, by release name.</summary>
    public IReadOnlyDictionary<string, ReleaseHealth> CurrentReleaseHealthToDate => _publishedToDate;

    /// <summary>
    /// Sessions on each current release's previous release over the same span from when that was
    /// made, keyed by the current release's name. The baseline a crash-free rate means anything against.
    /// </summary>
    public IReadOnlyDictionary<string, ReleaseHealth> PreviousReleaseHealthAtSameAge => _publishedPrevious;

    /// <summary>Sessions on each current release over the last day, by release name. Empty where there are none.</summary>
    public IReadOnlyDictionary<string, ReleaseHealth> CurrentReleaseHealth => _publishedHealth;

    /// <summary>How long the active-user counts stay good. They are counts per day, so an hour loses nothing.</summary>
    private static readonly TimeSpan ActiveUsersLifetime = TimeSpan.FromHours(1);

    private DateTimeOffset _activeReadAt = DateTimeOffset.MinValue;

    /// <summary>Devices with a session in the watched projects, as Sentry counts them. Null until read.</summary>
    public ActiveUsers? ActiveUsers { get; private set; }

    /// <summary>
    /// Reads how many devices use the watched apps over 24 hours, 7, 30 and 60 days, and per day
    /// over the 60, hourly. A failure keeps the last reading.
    /// </summary>
    public async Task ReadActiveUsersAsync(SentryApiClient client, AppSettings settings, CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now - _activeReadAt < ActiveUsersLifetime) return;

        try
        {
            List<string> ids = await client.GetProjectIdsAsync(settings.SentryOrganization, settings.WatchedSentryProjects, ct);
            if (ids.Count == 0) return;

            ActiveUsersSeries day = await client.GetActiveUsersAsync(settings.SentryOrganization, ids, "24h", "1h", ct);
            ActiveUsersSeries week = await client.GetActiveUsersAsync(settings.SentryOrganization, ids, "7d", "1h", ct);
            ActiveUsersSeries month = await client.GetActiveUsersAsync(settings.SentryOrganization, ids, "30d", "1h", ct);
            ActiveUsersSeries two = await client.GetActiveUsersAsync(settings.SentryOrganization, ids, "60d", "1d", ct);

            ActiveUsers = new ActiveUsers("Sentry", "devices", day.Total, week.Total, month.Total, [.. two.Daily.Select(n => (int?)n)], two.FirstDay, two.Total,
                two.CrashFreeDaily, CountsPeopleOverTime: false);
            _activeReadAt = now;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error($"Could not read Sentry's active users: {ex.Message}");
        }
    }

    /// <summary>Reads the current releases again on the next poll, as after a change of watched projects.</summary>
    public void InvalidateCurrentReleases()
    {
        _currentReadAt = DateTimeOffset.MinValue;
        _activeReadAt = DateTimeOffset.MinValue;
    }

    /// <summary>The newest release per watched project and platform, as last read.</summary>
    public IReadOnlyList<CurrentRelease> CurrentReleases => _publishedCurrent;

    /// <summary>
    /// Reads which release each platform is on now and how far each issue reaches there, then
    /// marks the issues. A release whose reach cannot be read leaves its project unjudged.
    /// </summary>
    public async Task EnrichCurrentReleasesAsync(
        SentryApiClient client, AppSettings settings, List<SentryIssueItem> issues, CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now - _currentReadAt >= CurrentReleaseLifetime)
        {
            try
            {
                List<string> projectIds = await client.GetProjectIdsAsync(
                    settings.SentryOrganization, settings.WatchedSentryProjects, ct);
                List<ReleaseRow> rows = await client.GetReleaseRowsAsync(
                    settings.SentryOrganization, settings.WatchedSentryProjects, projectIds,
                    settings.SentryEnvironment, ct);
                Dictionary<string, DateTimeOffset> created = [];
                foreach (CurrentRelease candidate in PickCurrentReleases(rows))
                {
                    try
                    {
                        if (await client.GetReleaseCreatedAsync(settings.SentryOrganization, candidate.Release, ct)
                            is { } at)
                            created[candidate.Release] = at;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Error($"Could not read when Sentry release {candidate.Release} was made: {ex.Message}");
                    }
                }

                List<CurrentRelease> current =
                [
                    .. PickCurrentReleases(rows, created, now)
                        .Select(c => c with { Created = created.TryGetValue(c.Release, out DateTimeOffset at) ? at : null }),
                ];

                Dictionary<string, ReleaseReach> reach = [];
                foreach (CurrentRelease release in current)
                {
                    try
                    {
                        Dictionary<string, int> day = await client.GetIssueUsersOnReleaseAsync(
                            settings.SentryOrganization, settings.WatchedSentryProjects, release.Release,
                            release.Platform, "24h", ct);
                        Dictionary<string, int> week = await client.GetIssueUsersOnReleaseAsync(
                            settings.SentryOrganization, settings.WatchedSentryProjects, release.Release,
                            release.Platform, SentryApiClient.ReleaseWindow, ct);
                        reach[release.Key] = new ReleaseReach(day, week);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Error($"Could not read issue reach on Sentry release {release.Release}: {ex.Message}");
                    }
                }

                Dictionary<string, ReleaseHealth> health = [];
                try
                {
                    health = await client.GetReleaseHealthAsync(
                        settings.SentryOrganization, [.. current.Select(c => c.Release).Distinct()], projectIds, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A rate is context for the crashes, not a condition for showing them.
                    Log.Error($"Could not read sessions for Sentry's current releases: {ex.Message}");
                }

                (Dictionary<string, ReleaseHealth> toDate, Dictionary<string, ReleaseHealth> previous) =
                    await ReadBaselinesAsync(client, settings.SentryOrganization, current, created, projectIds, now, ct);

                _current = current;
                _reach = reach;
                _health = health;
                _toDate = toDate;
                _previousAtSameAge = previous;
                _currentReadAt = now;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Without the lens the list is still ranked by overall reach, which is what it
                // was before there was one.
                Log.Error($"Could not read Sentry's current releases: {ex.Message}");
            }
        }

        ApplyCurrentReleases(issues, _current, _reach, _currentReadAt);
    }

    /// <summary>Longest span a release is measured over since it was made.</summary>
    private static readonly TimeSpan BaselineSpan = TimeSpan.FromDays(14);

    /// <summary>
    /// Each current release's sessions since it was made, and its previous release's over the
    /// same span from when that one was made. A release whose dates cannot be read has neither,
    /// which leaves its rate unjudged rather than judged against the wrong span.
    /// </summary>
    private static async Task<(Dictionary<string, ReleaseHealth>, Dictionary<string, ReleaseHealth>)> ReadBaselinesAsync(
        SentryApiClient client, string organization, List<CurrentRelease> current,
        Dictionary<string, DateTimeOffset> created, IReadOnlyCollection<string> projectIds, DateTimeOffset now,
        CancellationToken ct)
    {
        Dictionary<string, ReleaseHealth> toDate = [];
        Dictionary<string, ReleaseHealth> previous = [];

        foreach (CurrentRelease release in current)
        {
            if (!created.TryGetValue(release.Release, out DateTimeOffset madeAt)) continue;

            TimeSpan age = now - madeAt;
            if (age > BaselineSpan) age = BaselineSpan;
            if (age <= TimeSpan.Zero) continue;

            try
            {
                if (await client.GetReleaseHealthBetweenAsync(organization, release.Release, now - age, now, projectIds, ct)
                    is { } mine)
                    toDate[release.Release] = mine;

                if (release.Previous.Length == 0) continue;
                if (await client.GetReleaseCreatedAsync(organization, release.Previous, ct) is not { } previousAt)
                    continue;

                // Measured from when it was made, as the current one is, and over as long.
                DateTimeOffset start = now - age == madeAt ? previousAt : previousAt + (now - age - madeAt);
                if (await client.GetReleaseHealthBetweenAsync(organization, release.Previous, start, start + age, projectIds, ct)
                    is { } theirs)
                    previous[release.Release] = theirs;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error($"Could not read the baseline for Sentry release {release.Release}: {ex.Message}");
            }
        }

        return (toDate, previous);
    }

    /// <summary>
    /// Marks each issue with its reach on the current releases of its project.
    /// </summary>
    /// <param name="reach">
    /// Reach per current release, by <see cref="CurrentRelease.Key"/>. A release missing here
    /// could not be read, and its whole project is left unjudged rather than having its issues
    /// called old.
    /// </param>
    /// <param name="readAt">
    /// When the reach was read. An issue absent from it but seen since may simply be newer than
    /// the reading, so it is left unjudged rather than called old.
    /// </param>
    public static void ApplyCurrentReleases(
        IEnumerable<SentryIssueItem> issues,
        IReadOnlyCollection<CurrentRelease> current,
        IReadOnlyDictionary<string, ReleaseReach> reach,
        DateTimeOffset? readAt = null)
    {
        foreach (SentryIssueItem issue in issues)
        {
            List<CurrentRelease> mine =
                [.. current.Where(c => string.Equals(c.Project, issue.ProjectSlug, StringComparison.OrdinalIgnoreCase))];

            issue.IsReleaseJudged = mine.Count > 0 && mine.All(c => reach.ContainsKey(c.Key));
            issue.CurrentReleaseUsers24h = 0;
            issue.CurrentReleaseUsers7d = 0;
            issue.CurrentReleasesHit = "";
            issue.NewestBuildMadeAt = null;
            Dictionary<string, (int Day, int Week)> byRelease = [];
            issue.ReachByRelease = byRelease;
            if (!issue.IsReleaseJudged) continue;

            List<string> hit = [];
            foreach (CurrentRelease release in mine)
            {
                ReleaseReach r = reach[release.Key];
                int week = r.Week.GetValueOrDefault(issue.Id);
                if (week == 0) continue;

                // One person is on one platform at a time, so the platforms add up.
                issue.CurrentReleaseUsers24h += r.Day.GetValueOrDefault(issue.Id);
                issue.CurrentReleaseUsers7d += week;
                byRelease[release.Key] = (r.Day.GetValueOrDefault(issue.Id), week);
                if (release.Created is { } made && (issue.NewestBuildMadeAt is null || made > issue.NewestBuildMadeAt))
                    issue.NewestBuildMadeAt = made;
                hit.Add(release.Label);
            }

            issue.CurrentReleasesHit = string.Join(", ", hit);
            if (hit.Count == 0 && readAt is { } read && issue.LastSeen > read) issue.IsReleaseJudged = false;
        }
    }

    /// <summary>
    /// Points each issue at an older unresolved one in its project with the same title. Sentry
    /// sometimes files a crash it has seen before under a new id after a change in its stack,
    /// which moves the culprit too, so only the title is compared. The new one then reads as new
    /// and unowned while the old one holds the notes and the fix. It is a hint, not a merge: the
    /// title can match for different causes.
    /// </summary>
    /// <remarks>
    /// Only an older one someone is on is named, the newest such: that is where the notes and the
    /// fix are, and the case worth the hint, a crash reading as new and unowned while its fix is
    /// on its way. Generic titles such as an ANR are shared by many unrelated issues, and naming
    /// an older one nobody is on would put a guess on most cards for nothing to act on. Run it
    /// after the fix states are settled.
    /// </remarks>
    public static void LinkRegroupings(IEnumerable<SentryIssueItem> issues)
    {
        foreach (var group in issues.GroupBy(i => (i.ProjectSlug.ToLowerInvariant(), i.Title)))
        {
            List<SentryIssueItem> byAge = [.. group.OrderBy(i => i.FirstSeen)];
            for (int n = 0; n < byAge.Count; n++)
            {
                List<SentryIssueItem> older = byAge.Take(n).ToList();
                byAge[n].SameAs = older.LastOrDefault(i => i.FixState != FixState.Unowned);
            }
        }
    }

    /// <summary>Most people reached first, now or over all time.</summary>
    /// <remarks>
    /// Now is the shipped app: people on the current release today, then this week, then the
    /// fortnight, so a crash that was mostly fixed long ago drops down and one taking off this
    /// morning comes up. An issue that could not be judged against a release is ranked by its
    /// fortnight's daily and weekly average instead (see <see cref="SentryIssueItem.NowDailyReach"/>).
    /// All time says how much a long-running crash has cost. The other count breaks a tie, then events.
    /// </remarks>
    public static IEnumerable<SentryIssueItem> Ranked(IEnumerable<SentryIssueItem> issues, bool allTime) =>
        allTime
            ? issues.OrderByDescending(i => i.UserCount)
                .ThenByDescending(i => i.RecentUserCount)
                .ThenByDescending(i => i.EventCount)
            : issues.OrderByDescending(i => i.NowDailyReach)
                .ThenByDescending(i => i.NowWeeklyReach)
                .ThenByDescending(i => i.RecentUserCount)
                .ThenByDescending(i => i.UserCount)
                .ThenByDescending(i => i.RecentEventCount);

    public void Reset()
    {
        _releases.Clear();
        _current = [];
        _reach = [];
        _health = [];
        _toDate = [];
        _previousAtSameAge = [];
        PublishCurrentReleases();
        ActiveUsers = null;
        _activeReadAt = DateTimeOffset.MinValue;
        _currentReadAt = DateTimeOffset.MinValue;
    }

    public StatusParts GetStatusParts(SentrySnapshot snapshot)
    {
        StatusParts parts = new();
        int count = snapshot.Issues.Count;
        if (count > 0)
            parts.Add($"{count} Sentry issue{(count != 1 ? "s" : "")}");
        return parts;
    }
}
