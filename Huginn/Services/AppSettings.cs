using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Huginn.Models;

namespace Huginn.Services;

public sealed partial class AppSettings
{
    /// <summary>
    /// Names a separate set of settings and credentials, from the HUGINN_PROFILE environment
    /// variable. Without it every build on the machine shares one settings file, so running a
    /// development build alongside an installed one has each overwriting the other's work.
    /// </summary>
    /// <remarks>
    /// Read from the environment directly rather than by pointing APPDATA elsewhere:
    /// <see cref="Environment.GetFolderPath"/> asks the shell for the known folder and ignores
    /// the variable entirely.
    /// </remarks>
    public static string Profile { get; } =
        Environment.GetEnvironmentVariable("HUGINN_PROFILE")?.Trim() ?? "";

    /// <summary>This profile's folder name, which also names its one running copy.</summary>
    internal static string FolderName => Profile.Length == 0 ? "Huginn" : $"Huginn-{Profile}";

    /// <summary>Prefix for this profile's credential entries.</summary>
    public static string CredentialPrefix => Profile.Length == 0 ? "Huginn" : $"Huginn-{Profile}";

    internal static readonly string SettingsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), FolderName);

    private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

    private static readonly string CredentialTarget = $"{CredentialPrefix}:ADO:PAT";
    private static readonly string SentryCredentialTarget = $"{CredentialPrefix}:Sentry:Token";

    /// <summary>
    /// The same entries under the default profile. A named profile falls back to them so a
    /// development run works without re-entering tokens, and never writes to them.
    /// </summary>
    private const string SharedCredentialTarget = "Huginn:ADO:PAT";
    private const string SharedSentryCredentialTarget = "Huginn:Sentry:Token";

    private readonly ICredentialStore _credentialStore;

    /// <summary>
    /// Settings this build has no property for, kept so they survive being written back. Saving
    /// serialises a fixed set of fields, so without this any key a different version owns is
    /// erased the moment this one saves, and two versions on a machine wipe each other.
    /// </summary>
    private Dictionary<string, JsonElement>? _unrecognised;
    private string? _cachedPat;
    private string? _cachedSentryToken;

    public string Organization { get; set; } = "";
    public string Project { get; set; } = "";
    public int PollIntervalMinutes { get; set; } = 5;

    /// <summary>
    /// Sentry is polled less often than Azure DevOps. Each poll re-reads the same window and then
    /// pays a throttled request per issue for its version, so a faster cadence buys nothing.
    /// </summary>
    public int SentryPollIntervalMinutes { get; set; } = 10;

    // Sentry
    public string SentryOrganization { get; set; } = "";
    public string SentryRegionUrl { get; set; } = "https://sentry.io";
    public List<string> WatchedSentryProjects { get; set; } = [];

    /// <summary>
    /// The branch releases ship from, e.g. "release". A crash whose fix is merged is called
    /// released once the merge is on this branch, and fixed but not released until then. Empty
    /// leaves every merged fix as not released, since nothing says where shipping happens.
    /// </summary>
    public string SentryReleasedBranch { get; set; } = "";

    /// <summary>
    /// The day of the week a release is cut, so a fix that is merged but not released can say
    /// when it is next picked up. Null when releases are not cut on a fixed day.
    /// </summary>
    public DayOfWeek? SentryReleaseCutDay { get; set; }

    /// <summary>
    /// The Sentry environment the shipped app reports as, e.g. "production". Current releases are
    /// picked from it alone, so test builds in other environments never count. Empty uses all.
    /// </summary>
    public string SentryEnvironment { get; set; } = "";

    /// <summary>
    /// When each fix was first seen on the branch releases ship from, keyed "pull request|branch".
    /// Kept across restarts, since a build is judged against it: forgetting it would make every
    /// released fix look newer than the build people run.
    /// </summary>
    public Dictionary<string, DateTimeOffset> ReleasedFixesSeen { get; set; } = [];

    /// <summary>
    /// A gauge the server emits with its own exact count of people who logged in, tagged window 1d, 7d
    /// or 30d, read from customMetrics in place of counting sampled requests. Empty for none.
    /// </summary>
    public string ActiveUsersMetric { get; set; } = "";

    /// <summary>Lines the now strip last showed, so it can hold their room before they arrive.</summary>
    public int NowStripLines { get; set; }

    /// <summary>
    /// First sightings kept, the newest. Forgetting one by age would record it again as now and
    /// make a fix that long ago failed look newer than the build. A count bounds the file instead.
    /// </summary>
    private const int ReleasedFixMemory = 500;

    /// <summary>
    /// When the fix was first seen on the branch, recording now when this is the first time.
    /// Saves only when something was recorded.
    /// </summary>
    public DateTimeOffset FirstSeenReleased(int pullRequestId, string branch, DateTimeOffset now)
    {
        string key = $"{pullRequestId}|{branch}";
        if (ReleasedFixesSeen.TryGetValue(key, out DateTimeOffset seen)) return seen;

        ReleasedFixesSeen[key] = seen = now;
        foreach (string oldest in ReleasedFixesSeen.OrderByDescending(e => e.Value).Skip(ReleasedFixMemory).Select(e => e.Key).ToList())
            ReleasedFixesSeen.Remove(oldest);

        Save();
        return seen;
    }

    /// <summary>
    /// Result codes that mean the caller gave up rather than the server failing, such as 499 for
    /// a client that closed the connection. A route failing only with these is the client's doing.
    /// </summary>
    public List<int> CallerGaveUpCodes { get; set; } = [499];

    /// <summary>
    /// The Azure DevOps repository whose tags mark server deploys, in the project above. Empty
    /// leaves the deploy unknown, so no failure is called new since it.
    /// </summary>
    public string DeployRepository { get; set; } = "";

    /// <summary>Tag prefixes a deploy leaves, e.g. "deploy/". The newest tag under any of them is the live deploy.</summary>
    public List<string> DeployTagPrefixes { get; set; } = [];

    /// <summary>
    /// Branch policies, by type or name, that one of your pull requests may still be waiting on
    /// and count as ready to complete, e.g. "Minimum number of reviewers" for a team that
    /// arranges votes itself. Empty for Azure DevOps' own meaning: every blocking policy passed.
    /// </summary>
    public List<string> ReadyMayWaitOn { get; set; } = [];

    /// <summary>
    /// Sentry issues the user has muted, keyed by issue id, holding how big each was at the time.
    /// </summary>
    public Dictionary<string, SentryAcknowledgement> MutedSentryIssues { get; set; } = [];

    /// <summary>
    /// Issues Huginn has raised and the user has not dismissed, keyed by issue id with the reason
    /// it was raised. Persisted, because an alert the user never saw must survive a restart.
    /// </summary>
    public Dictionary<string, string> FlaggedSentryIssues { get; set; } = [];

    /// <summary>
    /// Issues listed by the last poll, so one first seen just before it is not raised as new twice.
    /// Persisted, because a restart must not forget what it has already announced.
    /// </summary>
    public List<string> KnownSentryIssues { get; set; } = [];

    /// <summary>
    /// Issues already raised as regressed, so a restart does not raise every one of them again.
    /// </summary>
    public List<string> KnownSentryRegressions { get; set; } = [];

    /// <summary>
    /// Issues assigned to someone else, with their recent reach when Huginn last measured them, so
    /// one set aside that roughly doubles can come back. Persisted for the same reason as a mute.
    /// </summary>
    public Dictionary<string, SentryAcknowledgement> AssignedSentryIssues { get; set; } = [];

    /// <summary>
    /// Cloud roles to judge per watched resource, keyed by query app id, for a resource several
    /// services share. A resource with no entry is judged whole.
    /// </summary>
    public Dictionary<string, List<string>> AppInsightsRoles { get; set; } = [];

    /// <summary>
    /// When Sentry was last read. An issue is new when Sentry first saw it after this, and null
    /// means no poll has completed, which is a baseline rather than a backlog to announce.
    /// </summary>
    public DateTimeOffset? SentryCheckedAt { get; set; }

    /// <summary>
    /// Service findings the user has muted, keyed by finding id, holding how bad each was at the
    /// time. Kept separate from the Sentry equivalents rather than unified, because renaming
    /// persisted keys would silently discard whatever is already muted.
    /// </summary>
    public Dictionary<string, double> MutedFindings { get; set; } = [];

    /// <summary>Findings raised and not yet dismissed, keyed by finding id with the reason.</summary>
    public Dictionary<string, string> FlaggedFindings { get; set; } = [];

    /// <summary>How often Application Insights is examined. These are aggregate queries over a
    /// window, so a faster cadence mostly re-reads the same numbers.</summary>
    public int AppInsightsPollIntervalMinutes { get; set; } = 15;

    /// <summary>
    /// How far back each rule looks. Short reacts fast but is noisy on low traffic; long is
    /// steady but slow to notice. There is no right answer, so it is yours to set.
    /// </summary>
    public int AppInsightsWindowMinutes { get; set; } = 60;

    /// <summary>The windows the settings offer, in minutes, shortest first.</summary>
    public static IReadOnlyList<int> AppInsightsWindowChoices { get; } = [60, 180, 360, 720, 1440, 4320, 10080];

    // Application Insights
    public string AppInsightsTenantId { get; set; } = "";

    /// <summary>
    /// Application registration presented at sign-in. Empty uses the Azure SDK development
    /// application, which needs no setup but is not the recommended posture for a production tenant.
    /// </summary>
    public string AppInsightsClientId { get; set; } = "";

    /// <summary>
    /// Watched resources, keyed by query app id. The value is the full ARM id where it is known,
    /// and a bare resource name for entries saved before the id was kept.
    /// </summary>
    public Dictionary<string, string> WatchedAppInsights { get; set; } = [];

    /// <summary>
    /// Operations and dependency targets that never become findings, as wildcard patterns.
    /// </summary>
    /// <remarks>
    /// Distinct from muting, which hides one finding that is genuinely yours. This is for traffic
    /// that is not yours at all: an internet-facing resource is probed constantly, and the probes
    /// are endlessly novel, so silencing them one at a time never finishes.
    /// </remarks>
    public List<string> IgnoredSubjects { get; set; } = [.. DefaultIgnoredSubjects];

    /// <summary>
    /// Subjects that are reported however quiet they are, overriding every suppression rule.
    /// </summary>
    /// <remarks>
    /// The rule that holds back quiet 404s cannot tell a scanner from a route of ours that is
    /// rarely called and broken. This is how the user settles that case once, having seen it in
    /// the held-back list, instead of the rule deciding on their behalf forever.
    /// </remarks>
    public List<string> AlwaysShownSubjects { get; set; } = [];

    /// <summary>Whether a subject has been promoted past the suppression rules.</summary>
    public bool IsAlwaysShown(string subject) =>
        AlwaysShownSubjects.Any(p => Glob.Matches(p, subject));

    /// <summary>
    /// The probe families an internet-facing resource sees constantly. Kept to shapes that are
    /// unmistakably nobody's application, because every entry here is Huginn deciding something
    /// does not matter on the user's behalf, and that is how a real failure stays hidden. The
    /// settings view shows what each rule is currently suppressing, so an over-broad one is
    /// visible rather than silent.
    /// </summary>
    public static readonly string[] DefaultIgnoredSubjects =
    [
        "*.php",
        "*/wp-admin/*",
        "*/wp-json/*",
        "*phpmyadmin*",
        "*/etc/passwd",
        "*/manager/html",
        "*/jmx-console/*",
        "*/realms/master/*",
        "*/api/v1/database/*",
        "*/.env",
        "*/.git/*",
        "*/actuator/*",
        "*/cgi-bin/*",
    ];

    /// <summary>Resource name for a watched entry, whichever form the value takes.</summary>
    public static string NameOf(string value) =>
        value.StartsWith('/') ? value[(value.LastIndexOf('/') + 1)..] : value;

    /// <summary>ARM id for a watched entry, empty when only the name was stored.</summary>
    public static string ResourceIdOf(string value) => value.StartsWith('/') ? value : "";

    // Window state (only size/position are recorded when in Normal state)
    public double? WindowX { get; set; }
    public double? WindowY { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public int WindowState { get; set; } // 0=Normal, 1=Minimized, 2=Maximized

    // Pipeline monitoring
    public List<int> WatchedPipelineIds { get; set; } = [];
    public bool MonitorMyBuilds { get; set; } = true;

    // Acknowledgements (build IDs and PR IDs that the user has dismissed from the badge).
    // A new build run gets a new ID, so it naturally re-appears.
    public List<int> AcknowledgedBuildIds { get; set; } = [];
    public List<int> AcknowledgedPrIds { get; set; } = [];

    /// <summary>
    /// Whether opening a finding in the Azure portal first explains what the portal will show.
    /// </summary>
    /// <remarks>
    /// The portal opens its queries hub over the view and may flatten the editor into Simple
    /// mode, and neither can be set from the URL, so the query looks absent when it is not.
    /// </remarks>
    public bool ExplainPortalView { get; set; } = true;

    /// <summary>Ranks the crash list over all time rather than over the last fortnight.</summary>
    public bool RankSentryByAllTime { get; set; }

    /// <summary>
    /// Whether each source is used at all. One turned off is neither polled nor shown, and its
    /// missing setup raises nothing. On unless turned off, so settings saved before these existed
    /// keep every source.
    /// </summary>
    public bool AdoEnabled { get; set; } = true;

    /// <inheritdoc cref="AdoEnabled"/>
    public bool SentryEnabled { get; set; } = true;

    /// <inheritdoc cref="AdoEnabled"/>
    public bool AppInsightsEnabled { get; set; } = true;

    /// <summary>The pane given most of the window, or none when they share it evenly.</summary>
    public PaneKind FocusedPane { get; set; }

    /// <summary>
    /// Whether each source may interrupt with a desktop notification. Only the interruption: the
    /// panes and the badge show everything either way. On unless turned off, so settings saved
    /// before these existed keep notifying as they did.
    /// </summary>
    public bool NotifyPullRequests { get; set; } = true;

    /// <inheritdoc cref="NotifyPullRequests"/>
    public bool NotifyBuilds { get; set; } = true;

    /// <inheritdoc cref="NotifyPullRequests"/>
    public bool NotifyCrashes { get; set; } = true;

    /// <inheritdoc cref="NotifyPullRequests"/>
    public bool NotifyServices { get; set; } = true;

    /// <summary>
    /// What an agent presents to reach the MCP endpoint. Made once and kept, so a registration
    /// stays valid across restarts and updates.
    /// </summary>
    public string AgentToken { get; private set; } = "";

    /// <summary>The agent token, made and saved the first time it is asked for.</summary>
    public string EnsureAgentToken()
    {
        if (AgentToken.Length == 0)
        {
            AgentToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            Save();
        }
        return AgentToken;
    }

    public AppSettings(ICredentialStore credentialStore)
    {
        _credentialStore = credentialStore;
    }

    /// <summary>The Azure DevOps connection has everything it needs to attempt a poll.</summary>
    public bool IsAdoConfigured =>
        !string.IsNullOrWhiteSpace(Organization)
        && !string.IsNullOrWhiteSpace(Project)
        && !string.IsNullOrWhiteSpace(GetPat());

    /// <summary>The Application Insights connection has a signed-in account and something to watch.</summary>
    public bool IsAppInsightsConfigured => WatchedAppInsights.Count > 0;

    /// <summary>The Sentry connection has everything it needs to attempt a poll.</summary>
    public bool IsSentryConfigured =>
        !string.IsNullOrWhiteSpace(SentryOrganization)
        && !string.IsNullOrWhiteSpace(GetSentryToken())
        && WatchedSentryProjects.Count > 0;

    /// <summary>Credentials are present, whether or not anything has been picked to watch.</summary>
    public bool HasSentryCredentials =>
        !string.IsNullOrWhiteSpace(SentryOrganization)
        && !string.IsNullOrWhiteSpace(GetSentryToken());

    public string? GetPat()
    {
        _cachedPat ??= _credentialStore.Get(CredentialTarget)
                       ?? ReadShared(SharedCredentialTarget);
        return _cachedPat;
    }

    public bool SetPat(string pat)
    {
        _cachedPat = pat;
        return _credentialStore.Set(CredentialTarget, pat, "ADO PAT");
    }

    public string? GetSentryToken()
    {
        _cachedSentryToken ??= _credentialStore.Get(SentryCredentialTarget)
                               ?? ReadShared(SharedSentryCredentialTarget);
        return _cachedSentryToken;
    }

    public bool SetSentryToken(string token)
    {
        _cachedSentryToken = token;
        return _credentialStore.Set(SentryCredentialTarget, token, "Sentry token");
    }

    /// <summary>Base URL of the Sentry API, honoring the organization data region.</summary>
    public string GetSentryApiBaseUrl() => $"{SentryRegionUrl.TrimEnd('/')}/api/0";

    /// <summary>
    /// Auth tokens are account level rather than organization level, so this needs only the data
    /// region and is always openable.
    /// </summary>
    /// <summary>
    /// Borrows a credential from the default profile, read only. Returns nothing under the
    /// default profile itself, where it would just be the same lookup twice.
    /// </summary>
    private string? ReadShared(string target) =>
        Profile.Length == 0 ? null : _credentialStore.Get(target);

    public string GetSentryTokenPageUrl()
    {
        string region = string.IsNullOrWhiteSpace(SentryRegionUrl)
            ? "https://sentry.io"
            : SentryRegionUrl.TrimEnd('/');
        return $"{region}/settings/account/api/auth-tokens/";
    }

    public string GetWebBaseUrl() =>
        $"https://dev.azure.com/{Uri.EscapeDataString(Organization)}/{Uri.EscapeDataString(Project)}";

    public bool IsBuildAcknowledged(int id) => AcknowledgedBuildIds.Contains(id);
    public bool IsPrAcknowledged(int id) => AcknowledgedPrIds.Contains(id);

    public void SetBuildAcknowledged(int id, bool ack)
    {
        bool changed;
        if (ack)
        {
            changed = !AcknowledgedBuildIds.Contains(id);
            if (changed) AcknowledgedBuildIds.Add(id);
        }
        else
        {
            changed = AcknowledgedBuildIds.Remove(id);
        }
        if (changed) Save();
    }

    public void SetPrAcknowledged(int id, bool ack)
    {
        bool changed;
        if (ack)
        {
            changed = !AcknowledgedPrIds.Contains(id);
            if (changed) AcknowledgedPrIds.Add(id);
        }
        else
        {
            changed = AcknowledgedPrIds.Remove(id);
        }
        if (changed) Save();
    }

    /// <summary>
    /// Mutes a Sentry issue at its current size. It stays muted until it regresses or roughly
    /// doubles, so an unfixable crash goes quiet without going silent for good.
    /// </summary>
    /// <param name="userCount">People reached within <see cref="SentryIssueItem.RecentWindow"/>.</param>
    /// <param name="eventCount">Events within <see cref="SentryIssueItem.RecentWindow"/>.</param>
    public void MuteSentryIssue(string issueId, int userCount, int eventCount)
    {
        MutedSentryIssues[issueId] = new SentryAcknowledgement
        {
            UserCount = userCount,
            EventCount = eventCount,
            Window = SentryIssueItem.RecentWindow,
        };
        Save();
    }

    /// <summary>
    /// Whether a mute was measured over some other window than the one counts now cover, so
    /// comparing against it would call an unchanged issue worse.
    /// </summary>
    public bool IsSentryMuteMeasuredElsewhere(string issueId) =>
        MutedSentryIssues.TryGetValue(issueId, out SentryAcknowledgement? muted)
        && muted.Window != SentryIssueItem.RecentWindow;

    public void UnmuteSentryIssue(string issueId)
    {
        if (MutedSentryIssues.Remove(issueId)) Save();
    }

    /// <summary>Factor by which a muted issue must grow before it is worth raising again.</summary>
    private const int EscalationFactor = 2;

    /// <summary>
    /// True when a muted issue has grown enough, or returned, that the mute should be lifted.
    /// </summary>
    public bool HasOutgrownMute(string issueId, int userCount, int eventCount, bool isRegression)
    {
        if (!MutedSentryIssues.TryGetValue(issueId, out SentryAcknowledgement? muted)) return false;
        if (isRegression) return true;

        return HasOutgrown(muted, userCount, eventCount);
    }

    /// <summary>Whether an issue has roughly doubled since it was measured.</summary>
    private static bool HasOutgrown(SentryAcknowledgement at, int userCount, int eventCount)
    {
        // Guard the zero case: something measured at no users escalates on its first user.
        if (at.UserCount == 0 && at.EventCount == 0) return userCount > 0 || eventCount > 0;

        return userCount >= at.UserCount * EscalationFactor
            || eventCount >= at.EventCount * EscalationFactor;
    }

    /// <summary>
    /// Records an issue assigned to someone else at its current recent reach, and says whether it
    /// has doubled since it was last recorded. The first sighting only records, so assigning an
    /// issue never raises it.
    /// </summary>
    public bool RecordAssigned(string issueId, int userCount, int eventCount)
    {
        bool outgrown = AssignedSentryIssues.TryGetValue(issueId, out SentryAcknowledgement? at)
                        && at.Window == SentryIssueItem.RecentWindow
                        && HasOutgrown(at, userCount, eventCount);

        if (at is null || outgrown || at.Window != SentryIssueItem.RecentWindow)
        {
            AssignedSentryIssues[issueId] = new SentryAcknowledgement
            {
                UserCount = userCount,
                EventCount = eventCount,
                Window = SentryIssueItem.RecentWindow,
            };
            Save();
        }

        return outgrown;
    }

    /// <summary>Forgets the issues no longer assigned to someone else.</summary>
    public void PruneAssigned(HashSet<string> stillAssigned)
    {
        List<string> gone = [.. AssignedSentryIssues.Keys.Where(id => !stillAssigned.Contains(id))];
        foreach (string id in gone) AssignedSentryIssues.Remove(id);
        if (gone.Count > 0) Save();
    }

    public bool IsSentryIssueMuted(string issueId) => MutedSentryIssues.ContainsKey(issueId);

    /// <summary>Raises an issue so it stays at the top of the list until it is dismissed.</summary>
    public void FlagSentryIssue(string issueId, string reason)
    {
        // An issue already raised keeps its original reason: "new" then "worse" is still new.
        if (FlaggedSentryIssues.ContainsKey(issueId)) return;
        FlaggedSentryIssues[issueId] = reason;
        Save();
    }

    public void DismissSentryIssue(string issueId)
    {
        if (FlaggedSentryIssues.Remove(issueId)) Save();
    }

    public bool IsSentryIssueFlagged(string issueId) => FlaggedSentryIssues.ContainsKey(issueId);

    public string GetSentryFlagReason(string issueId) =>
        FlaggedSentryIssues.TryGetValue(issueId, out string? reason) ? reason : "";

    /// <summary>Records what a poll saw as the baseline that later polls compare to.</summary>
    public void SetSentryBaseline(
        IEnumerable<string> issueIds, IEnumerable<string> regressionIds, DateTimeOffset checkedAt)
    {
        KnownSentryIssues = [.. issueIds];
        KnownSentryRegressions = [.. regressionIds];
        SentryCheckedAt = checkedAt;
        Save();
    }

    public void MuteFinding(string id, double magnitude)
    {
        MutedFindings[id] = magnitude;
        Save();
    }

    public void UnmuteFinding(string id)
    {
        if (MutedFindings.Remove(id)) Save();
    }

    public bool IsFindingMuted(string id) => MutedFindings.ContainsKey(id);

    public double GetFindingMutedAt(string id) =>
        MutedFindings.TryGetValue(id, out double at) ? at : 0;

    /// <summary>True when a muted finding has grown enough to be worth raising again.</summary>
    public bool HasFindingOutgrownMute(string id, double magnitude, double factor)
    {
        if (!MutedFindings.TryGetValue(id, out double muted)) return false;
        return muted <= 0 ? magnitude > 0 : magnitude >= muted * factor;
    }

    public void FlagFinding(string id, string reason)
    {
        if (FlaggedFindings.ContainsKey(id)) return;
        FlaggedFindings[id] = reason;
        Save();
    }

    public void DismissFinding(string id)
    {
        if (FlaggedFindings.Remove(id)) Save();
    }

    public bool IsFindingFlagged(string id) => FlaggedFindings.ContainsKey(id);

    public string GetFindingFlagReason(string id) =>
        FlaggedFindings.TryGetValue(id, out string? reason) ? reason : "";

    /// <summary>Drops flags for findings that no longer appear.</summary>
    public void PruneFindingFlags(HashSet<string> alive)
    {
        List<string> gone = FlaggedFindings.Keys.Where(id => !alive.Contains(id)).ToList();
        foreach (string id in gone) FlaggedFindings.Remove(id);
        if (gone.Count > 0) Save();
    }

    /// <summary>Drops flags for issues that no longer come back from Sentry at all.</summary>
    public void PruneSentryFlags(HashSet<string> aliveIssueIds)
    {
        List<string> gone = FlaggedSentryIssues.Keys.Where(id => !aliveIssueIds.Contains(id)).ToList();
        foreach (string id in gone) FlaggedSentryIssues.Remove(id);
        if (gone.Count > 0) Save();
    }

    /// <summary>Drop acknowledgements for items that no longer appear in poll results.</summary>
    public void PruneAcknowledgements(HashSet<int> aliveBuildIds, HashSet<int> alivePrIds)
    {
        var removed = AcknowledgedBuildIds.RemoveAll(id => !aliveBuildIds.Contains(id));
        removed += AcknowledgedPrIds.RemoveAll(id => !alivePrIds.Contains(id));
        if (removed > 0) Save();
    }

    public void Save()
    {
        Directory.CreateDirectory(SettingsDir);
        var json = JsonSerializer.Serialize(new SettingsDto
        {
            Unrecognised = _unrecognised,
            Organization = Organization,
            Project = Project,
            PollIntervalMinutes = PollIntervalMinutes,
            SentryPollIntervalMinutes = SentryPollIntervalMinutes,
            SentryOrganization = SentryOrganization,
            SentryRegionUrl = SentryRegionUrl,
            WatchedSentryProjects = WatchedSentryProjects,
            SentryReleasedBranch = SentryReleasedBranch,
            SentryReleaseCutDay = SentryReleaseCutDay,
            SentryEnvironment = SentryEnvironment,
            ReleasedFixesSeen = ReleasedFixesSeen,
            NowStripLines = NowStripLines,
            ActiveUsersMetric = ActiveUsersMetric,
            CallerGaveUpCodes = CallerGaveUpCodes,
            DeployRepository = DeployRepository,
            DeployTagPrefixes = DeployTagPrefixes,
            ReadyMayWaitOn = ReadyMayWaitOn,
            MutedSentryIssues = MutedSentryIssues,
            FlaggedSentryIssues = FlaggedSentryIssues,
            KnownSentryIssues = KnownSentryIssues,
            KnownSentryRegressions = KnownSentryRegressions,
            AssignedSentryIssues = AssignedSentryIssues,
            AppInsightsRoles = AppInsightsRoles,
            SentryCheckedAt = SentryCheckedAt,
            MutedFindings = MutedFindings,
            FlaggedFindings = FlaggedFindings,
            AppInsightsPollIntervalMinutes = AppInsightsPollIntervalMinutes,
            AppInsightsWindowMinutes = AppInsightsWindowMinutes,
            AppInsightsTenantId = AppInsightsTenantId,
            AppInsightsClientId = AppInsightsClientId,
            WatchedAppInsights = WatchedAppInsights,
            IgnoredSubjects = IgnoredSubjects,
            AlwaysShownSubjects = AlwaysShownSubjects,
            WindowX = WindowX,
            WindowY = WindowY,
            WindowWidth = WindowWidth,
            WindowHeight = WindowHeight,
            WindowState = WindowState,
            WatchedPipelineIds = WatchedPipelineIds,
            MonitorMyBuilds = MonitorMyBuilds,
            AcknowledgedBuildIds = AcknowledgedBuildIds,
            AcknowledgedPrIds = AcknowledgedPrIds,
            ExplainPortalView = ExplainPortalView,
            RankSentryByAllTime = RankSentryByAllTime,
            NotifyPullRequests = NotifyPullRequests,
            NotifyBuilds = NotifyBuilds,
            NotifyCrashes = NotifyCrashes,
            NotifyServices = NotifyServices,
            AdoEnabled = AdoEnabled,
            SentryEnabled = SentryEnabled,
            AppInsightsEnabled = AppInsightsEnabled,
            FocusedPane = FocusedPane == PaneKind.None ? null : FocusedPane.ToString(),
            AgentToken = AgentToken,
        }, SettingsJsonContext.Default.SettingsDto);
        File.WriteAllText(SettingsPath, json);
    }

    /// <summary>Saved findings rekeyed to the id each has now. Two that become one keep the first.</summary>
    private static Dictionary<string, T> ByCurrentId<T>(Dictionary<string, T>? saved)
    {
        Dictionary<string, T> current = [];
        foreach ((string id, T value) in saved ?? [])
            current.TryAdd(ServiceFinding.CurrentId(id), value);
        return current;
    }

    public static AppSettings Load(ICredentialStore credentialStore)
    {
        if (!File.Exists(SettingsPath))
            return new AppSettings(credentialStore);

        try
        {
            var json = File.ReadAllText(SettingsPath);
            var dto = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.SettingsDto);
            if (dto == null) return new AppSettings(credentialStore);

            return new AppSettings(credentialStore)
            {
                _unrecognised = dto.Unrecognised,
                Organization = dto.Organization ?? "",
                Project = dto.Project ?? "",
                PollIntervalMinutes = dto.PollIntervalMinutes > 0 ? dto.PollIntervalMinutes : 5,
                SentryPollIntervalMinutes =
                    dto.SentryPollIntervalMinutes > 0 ? dto.SentryPollIntervalMinutes : 10,
                SentryOrganization = dto.SentryOrganization ?? "",
                SentryRegionUrl = string.IsNullOrWhiteSpace(dto.SentryRegionUrl)
                    ? "https://sentry.io"
                    : dto.SentryRegionUrl,
                WatchedSentryProjects = dto.WatchedSentryProjects ?? [],
                SentryReleasedBranch = dto.SentryReleasedBranch ?? "",
                SentryReleaseCutDay = dto.SentryReleaseCutDay,
                SentryEnvironment = dto.SentryEnvironment ?? "",
                ReleasedFixesSeen = dto.ReleasedFixesSeen ?? [],
                NowStripLines = dto.NowStripLines,
                ActiveUsersMetric = dto.ActiveUsersMetric ?? "",
                CallerGaveUpCodes = dto.CallerGaveUpCodes ?? [499],
                DeployRepository = dto.DeployRepository ?? "",
                DeployTagPrefixes = dto.DeployTagPrefixes ?? [],
                ReadyMayWaitOn = dto.ReadyMayWaitOn ?? [],
                MutedSentryIssues = dto.MutedSentryIssues ?? [],
                FlaggedSentryIssues = dto.FlaggedSentryIssues ?? [],
                KnownSentryIssues = dto.KnownSentryIssues ?? [],
                KnownSentryRegressions = dto.KnownSentryRegressions ?? [],
                AssignedSentryIssues = dto.AssignedSentryIssues ?? [],
                AppInsightsRoles = dto.AppInsightsRoles ?? [],
                SentryCheckedAt = dto.SentryCheckedAt,
                MutedFindings = ByCurrentId(dto.MutedFindings),
                FlaggedFindings = ByCurrentId(dto.FlaggedFindings),
                AppInsightsPollIntervalMinutes =
                    dto.AppInsightsPollIntervalMinutes > 0 ? dto.AppInsightsPollIntervalMinutes : 15,
                AppInsightsWindowMinutes =
                    dto.AppInsightsWindowMinutes > 0 ? dto.AppInsightsWindowMinutes : 60,
                AppInsightsTenantId = dto.AppInsightsTenantId ?? "",
                AppInsightsClientId = dto.AppInsightsClientId ?? "",
                WatchedAppInsights = dto.WatchedAppInsights ?? [],
                IgnoredSubjects = dto.IgnoredSubjects ?? [.. DefaultIgnoredSubjects],
                AlwaysShownSubjects = dto.AlwaysShownSubjects ?? [],
                WindowX = dto.WindowX,
                WindowY = dto.WindowY,
                WindowWidth = dto.WindowWidth,
                WindowHeight = dto.WindowHeight,
                WindowState = dto.WindowState,
                WatchedPipelineIds = dto.WatchedPipelineIds ?? [],
                MonitorMyBuilds = dto.MonitorMyBuilds,
                AcknowledgedBuildIds = dto.AcknowledgedBuildIds ?? [],
                AcknowledgedPrIds = dto.AcknowledgedPrIds ?? [],
                ExplainPortalView = dto.ExplainPortalView,
                RankSentryByAllTime = dto.RankSentryByAllTime,
                NotifyPullRequests = dto.NotifyPullRequests,
                NotifyBuilds = dto.NotifyBuilds,
                NotifyCrashes = dto.NotifyCrashes,
                NotifyServices = dto.NotifyServices,
                AdoEnabled = dto.AdoEnabled,
                SentryEnabled = dto.SentryEnabled,
                AppInsightsEnabled = dto.AppInsightsEnabled,
                // By exact name only: TryParse alone also takes "2", or "AzureDevOps,Sentry" as flags.
                FocusedPane = Enum.TryParse(dto.FocusedPane, out PaneKind pane) && Enum.GetName(pane) == dto.FocusedPane
                    ? pane
                    : PaneKind.None,
                AgentToken = dto.AgentToken ?? "",
            };
        }
        catch
        {
            return new AppSettings(credentialStore);
        }
    }

    private sealed class SettingsDto
    {
        /// <summary>Everything in the file that none of the properties below claim.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Unrecognised { get; set; }

        public string? Organization { get; set; }
        public string? Project { get; set; }
        public int PollIntervalMinutes { get; set; }
        public int SentryPollIntervalMinutes { get; set; } = 10;
        public string? SentryOrganization { get; set; }
        public string? SentryRegionUrl { get; set; }
        public List<string>? WatchedSentryProjects { get; set; }
        public string? SentryReleasedBranch { get; set; }
        public DayOfWeek? SentryReleaseCutDay { get; set; }
        public string? SentryEnvironment { get; set; }
        public Dictionary<string, DateTimeOffset>? ReleasedFixesSeen { get; set; }
        public int NowStripLines { get; set; }
        public string? ActiveUsersMetric { get; set; }
        public List<int>? CallerGaveUpCodes { get; set; }
        public string? DeployRepository { get; set; }
        public List<string>? DeployTagPrefixes { get; set; }
        public List<string>? ReadyMayWaitOn { get; set; }
        public Dictionary<string, SentryAcknowledgement>? MutedSentryIssues { get; set; }
        public Dictionary<string, string>? FlaggedSentryIssues { get; set; }
        public List<string>? KnownSentryIssues { get; set; }
        public List<string>? KnownSentryRegressions { get; set; }
        public Dictionary<string, SentryAcknowledgement>? AssignedSentryIssues { get; set; }
        public Dictionary<string, List<string>>? AppInsightsRoles { get; set; }
        public DateTimeOffset? SentryCheckedAt { get; set; }
        public Dictionary<string, double>? MutedFindings { get; set; }
        public Dictionary<string, string>? FlaggedFindings { get; set; }
        public int AppInsightsPollIntervalMinutes { get; set; } = 15;
        public int AppInsightsWindowMinutes { get; set; } = 60;
        public string? AppInsightsTenantId { get; set; }
        public string? AppInsightsClientId { get; set; }
        public Dictionary<string, string>? WatchedAppInsights { get; set; }
        public List<string>? IgnoredSubjects { get; set; }
        public List<string>? AlwaysShownSubjects { get; set; }
        public double? WindowX { get; set; }
        public double? WindowY { get; set; }
        public double? WindowWidth { get; set; }
        public double? WindowHeight { get; set; }
        public int WindowState { get; set; }
        public List<int>? WatchedPipelineIds { get; set; }
        public bool MonitorMyBuilds { get; set; } = true;
        public List<int>? AcknowledgedBuildIds { get; set; }
        public List<int>? AcknowledgedPrIds { get; set; }
        public bool ExplainPortalView { get; set; } = true;
        public bool RankSentryByAllTime { get; set; }
        public bool NotifyPullRequests { get; set; } = true;
        public bool NotifyBuilds { get; set; } = true;
        public bool NotifyCrashes { get; set; } = true;
        public bool NotifyServices { get; set; } = true;
        public bool AdoEnabled { get; set; } = true;
        public bool SentryEnabled { get; set; } = true;
        public bool AppInsightsEnabled { get; set; } = true;
        public string? FocusedPane { get; set; }
        public string? AgentToken { get; set; }
    }

    [JsonSerializable(typeof(SettingsDto))]
    [JsonSourceGenerationOptions(WriteIndented = true)]
    private sealed partial class SettingsJsonContext : JsonSerializerContext;
}
