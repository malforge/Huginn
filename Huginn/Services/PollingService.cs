using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>
/// Orchestrates periodic polling of PRs and builds via dedicated monitors.
/// Owns the timer, API client lifecycle, and authentication.
/// </summary>
public sealed class PollingService : IDisposable
{
    private AdoApiClient? _client;
    private string _myUserId = "";
    private CancellationTokenSource? _cts;
    private Task? _adoLoop;
    private Task? _sentryLoop;
    private Task? _appInsightsLoop;
    private volatile bool _authFailed;
    private readonly AppSettings _settings;
    private readonly PrMonitor _prMonitor = new();
    private readonly BuildMonitor _buildMonitor = new();
    private readonly SentryMonitor _sentryMonitor = new();
    private readonly FixResolver _fixResolver = new();
    private SentryApiClient? _sentry;
    private readonly AppInsightsMonitor _appInsightsMonitor = new();
    private readonly SemaphoreSlim _pollLock = new(1, 1);
    private readonly SemaphoreSlim _sentryLock = new(1, 1);
    private readonly SemaphoreSlim _appInsightsLock = new(1, 1);

    // When each source last finished, so a refresh that was not asked for explicitly can leave
    // the expensive ones alone.
    private DateTimeOffset _sentryLastPolled = DateTimeOffset.MinValue;
    private DateTimeOffset _appInsightsLastPolled = DateTimeOffset.MinValue;

    public event Action<PollResult>? PollCompleted;
    // Batches rather than single items, so one poll produces one announcement per source
    // however much it found.
    public event Action<List<PullRequestItem>>? NewPullRequestsDetected;
    public event Action<List<BuildItem>>? NewBuildFailuresDetected;
    public event Action<SentryAlerts>? SentryAlertsDetected;
    public event Action<string>? StatusChanged;
    public event Action<string>? ErrorOccurred;

    public PollingService(AppSettings settings)
    {
        _settings = settings;
    }

    /// <summary>
    /// Starts every source that is turned on. Returns whether Azure DevOps connected, or true when
    /// it is off. The other sources start either way: one that is missing a token or failing to
    /// sign in must not stop the rest from reporting.
    /// </summary>
    public async Task<bool> StartAsync()
    {
        Stop();
        _authFailed = false;

        bool adoOk = !_settings.AdoEnabled || await ConnectAzureDevOpsAsync();
        if (adoOk && _settings.AdoEnabled) StatusChanged?.Invoke("Connected");

        ConnectSentry();

        _cts = new CancellationTokenSource();

        // Each source keeps its own cadence: they are independent, and forcing the slow one to
        // the fast one only re-reads the same data. A source turned off has no client, or returns
        // at once, so its loop costs nothing.
        _adoLoop = LoopAsync(PollAzureDevOpsOnceAsync, () => _settings.PollIntervalMinutes, _cts.Token);
        _sentryLoop = LoopAsync(PollSentryOnceAsync, () => _settings.SentryPollIntervalMinutes, _cts.Token);
        _appInsightsLoop = LoopAsync(
            PollAppInsightsOnceAsync, () => _settings.AppInsightsPollIntervalMinutes, _cts.Token);
        return adoOk;
    }

    /// <summary>Signs in to Azure DevOps, reporting any failure through <see cref="ErrorOccurred"/>.</summary>
    private async Task<bool> ConnectAzureDevOpsAsync()
    {
        // Cleared first, so a failed sign-in cannot poll with the identity of an earlier one.
        _myUserId = "";
        var pat = _settings.GetPat();
        if (string.IsNullOrEmpty(pat))
        {
            ErrorOccurred?.Invoke("No PAT configured.");
            return false;
        }

        _client = new AdoApiClient(_settings.Organization, _settings.Project, pat);
        _client.AuthFailed += reason =>
        {
            _authFailed = true;
            ErrorOccurred?.Invoke($"Authentication failed: {reason}. Check your PAT.");
        };

        try
        {
            StatusChanged?.Invoke("Authenticating…");
            _myUserId = await _client.GetMyProfileIdAsync();
            if (string.IsNullOrEmpty(_myUserId))
            {
                ErrorOccurred?.Invoke("Failed to authenticate. Check your PAT and organization.");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Connection failed: {ex.Message}");
            return false;
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _client?.Dispose();
        _client = null;
        _sentry?.Dispose();
        _sentry = null;
        _prMonitor.Reset();
        _buildMonitor.Reset();
        _sentryMonitor.Reset();
        _fixResolver.Reset();
        _sentryEnrichedPosted = false;
        LatestDeploy = null;
        _deployReadFor = "";
        _appInsightsMonitor.Reset();
    }

    /// <summary>
    /// Builds the Sentry client when that connection is configured. It is deliberately separate
    /// from the Azure DevOps one, so a missing or broken Sentry token cannot stop PR and build
    /// monitoring, and vice versa.
    /// </summary>
    private void ConnectSentry()
    {
        _sentry?.Dispose();
        _sentry = null;

        if (!_settings.SentryEnabled || !_settings.IsSentryConfigured) return;

        _sentry = new SentryApiClient(_settings.GetSentryApiBaseUrl(), _settings.GetSentryToken()!);
        _sentry.AuthFailed += reason =>
            SentryFailed?.Invoke($"Sentry authentication failed: {reason}. Check the token.");
    }

    public event Action<string>? SentryFailed;
    /// <summary>The issues, and whether that is every one of them or only as many as a poll reads.</summary>
    /// <summary>
    /// A Sentry poll's issues, whether the list is complete, and whether they are enriched with
    /// versions, release reach and fix states. An unenriched list is posted only until the first
    /// enriched one, so the window has something to show, and as copies the poll then leaves alone.
    /// </summary>
    public event Action<List<SentryIssueItem>, bool, bool>? SentryPolled;

    /// <summary>An enriched list has been posted since connecting, so a poll's first pass is no longer needed.</summary>
    private bool _sentryEnrichedPosted;

    /// <summary>The newest server deploy, from its tag. Null until read, or when none is configured.</summary>
    public Deploy? LatestDeploy { get; private set; }

    private DateTimeOffset _deployReadAt = DateTimeOffset.MinValue;

    /// <summary>The repository and prefixes the reading was taken under, so a change of either reads again.</summary>
    private string _deployReadFor = "";

    /// <summary>How long the deploy reading stays good. Deploys come a few times a week.</summary>
    private static readonly TimeSpan DeployLifetime = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Reads the newest deploy tag, on Azure DevOps' beat. A failure keeps the last reading,
    /// since the deploy it names is still the newest one known.
    /// </summary>
    private async Task ReadDeployAsync(CancellationToken ct)
    {
        if (_client is null || _settings.DeployRepository.Length == 0 || _settings.DeployTagPrefixes.Count == 0)
        {
            LatestDeploy = null;
            return;
        }

        string readFor = _settings.DeployRepository + "|" + string.Join("|", _settings.DeployTagPrefixes);
        if (readFor != _deployReadFor)
        {
            LatestDeploy = null;
            _deployReadAt = DateTimeOffset.MinValue;
            _deployReadFor = readFor;
        }

        if (DateTimeOffset.UtcNow - _deployReadAt < DeployLifetime) return;

        try
        {
            // None found under these settings is an answer too: no deploy is known.
            LatestDeploy = await _client.GetNewestTagAsync(_settings.DeployRepository, _settings.DeployTagPrefixes, ct);
            _deployReadAt = DateTimeOffset.UtcNow;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error($"Could not read the newest deploy tag, keeping {LatestDeploy?.Tag ?? "none"}: {ex.Message}");
        }
    }

    /// <summary>
    /// How many people use the watched apps, as each source counts them: devices from Sentry,
    /// then people who logged in per watched Application Insights resource whose server counts them.
    /// </summary>
    public IReadOnlyList<ActiveUsers> ActiveUsers =>
    [
        .. _settings.SentryEnabled && _sentryMonitor.ActiveUsers is { } devices ? [devices] : Array.Empty<ActiveUsers>(),
        .. _settings.AppInsightsEnabled ? _appInsightsMonitor.ActiveUsers : [],
    ];

    /// <summary>The server build answering each watched Application Insights resource whose server names one.</summary>
    public IReadOnlyList<LiveBuild> LiveBuilds => _settings.AppInsightsEnabled ? _appInsightsMonitor.LiveBuilds : [];

    /// <summary>Reads Application Insights' active people again on the next poll.</summary>
    public void InvalidateActiveUsers() => _appInsightsMonitor.InvalidateActiveUsers();

    /// <summary>Reads Sentry's current releases again on the next poll.</summary>
    public void InvalidateSentryReleases() => _sentryMonitor.InvalidateCurrentReleases();

    /// <summary>The newest release per watched Sentry project and platform, as last read.</summary>
    public IReadOnlyList<CurrentRelease> SentryCurrentReleases => _sentryMonitor.CurrentReleases;

    /// <summary>Sessions on each current release over the last day, by release name.</summary>
    public IReadOnlyDictionary<string, ReleaseHealth> SentryCurrentReleaseHealth => _sentryMonitor.CurrentReleaseHealth;

    /// <summary>Sessions on each current release since it was made, by release name.</summary>
    public IReadOnlyDictionary<string, ReleaseHealth> SentryCurrentReleaseHealthToDate => _sentryMonitor.CurrentReleaseHealthToDate;

    /// <summary>Each current release's previous release at the same age, keyed by the current release.</summary>
    public IReadOnlyDictionary<string, ReleaseHealth> SentryPreviousReleaseHealth => _sentryMonitor.PreviousReleaseHealthAtSameAge;
    public event Action<List<ServiceFinding>>? NewServiceFindingsDetected;
    public event Action<string>? AppInsightsFailed;
    public event Action<List<ServiceFinding>>? AppInsightsPolled;

    /// <summary>What the rules held back on the last poll, for the settings view to show.</summary>
    public event Action<List<IgnoredSubject>>? AppInsightsSuppressed;

    /// <summary>Watched resources this poll could not read. Empty when everything was readable.</summary>
    public event Action<List<UnreadableResource>>? AppInsightsUnreadable;

    /// <summary>Refreshes every source, for the Refresh button.</summary>
    public Task PollNowAsync(CancellationToken ct = default) => PollNowAsync(force: true, ct);

    /// <summary>
    /// Refreshes what is worth refreshing. Azure DevOps always, because it is cheap and pull
    /// requests genuinely move minute to minute. Sentry and Application Insights only when their
    /// own interval has elapsed: their windows are measured in hours, so re-querying them because
    /// a window regained focus costs a lot and tells you nothing new.
    /// </summary>
    public Task PollNowAsync(bool force, CancellationToken ct = default)
    {
        List<Task> polls = [PollAzureDevOpsOnceAsync(ct)];

        if (force || Due(_sentryLastPolled, _settings.SentryPollIntervalMinutes))
            polls.Add(PollSentryOnceAsync(ct));

        if (force || Due(_appInsightsLastPolled, _settings.AppInsightsPollIntervalMinutes))
            polls.Add(PollAppInsightsOnceAsync(ct));

        return Task.WhenAll(polls);
    }

    private static bool Due(DateTimeOffset last, int intervalMinutes) =>
        DateTimeOffset.UtcNow - last >= TimeSpan.FromMinutes(Math.Max(1, intervalMinutes));

    /// <summary>
    /// Examines the watched Application Insights resources. Like Sentry, it reports its own
    /// failures rather than throwing, so it cannot take another source down with it.
    /// </summary>
    private async Task PollAppInsightsOnceAsync(CancellationToken ct = default)
    {
        if (!_settings.AppInsightsEnabled || _settings.WatchedAppInsights.Count == 0) return;
        if (!await _appInsightsLock.WaitAsync(0, ct)) return;

        try
        {
            var signIn = new AzureSignIn(
                "appinsights", _settings.AppInsightsTenantId, _settings.AppInsightsClientId);

            if (!signIn.HasStoredAccount)
            {
                AppInsightsFailed?.Invoke("Not signed in");
                return;
            }

            // Background polling never prompts: a browser window appearing unbidden every
            // quarter of an hour would be worse than going quiet and saying so.
            var (credential, _) = await signIn.GetCredentialAsync(allowPrompt: false, ct);
            using var client = new AppInsightsApiClient(credential);

            // Entries saved before the ARM id was kept hold only a name, which leaves the
            // portal links dead. Fill them in once rather than making the user re-pick.
            if (_settings.WatchedAppInsights.Values.Any(v => AppSettings.ResourceIdOf(v).Length == 0))
                await UpgradeWatchedResourcesAsync(client, ct);

            var components = _settings.WatchedAppInsights
                .Select(w => new AppInsightsComponent
                {
                    AppId = w.Key,
                    Name = AppSettings.NameOf(w.Value),
                    ResourceId = AppSettings.ResourceIdOf(w.Value),
                    Roles = _settings.AppInsightsRoles.TryGetValue(w.Key, out List<string>? roles) ? roles : [],
                })
                .ToList();

            // Whatever Sentry last read. Before it has read anything this is empty, and the
            // findings then call no version old rather than every version. The previous release
            // counts too: most people are still on it for days after a ship, and a route broken
            // for them is broken for most callers.
            IReadOnlyCollection<string> versions =
            [
                .. _sentryMonitor.CurrentReleases
                    .SelectMany(r => r.Previous.Length == 0 ? [r.Version] : new[] { r.Version, SentryRelease.Parse(r.Previous).Version })
                    .Distinct(),
            ];
            var snapshot = await _appInsightsMonitor.PollAsync(client, components, _settings, versions, LatestDeploy, ct);
            await _appInsightsMonitor.ReadActiveUsersAsync(client, components, _settings.ActiveUsersMetric, ct);
            await _appInsightsMonitor.ReadLiveBuildsAsync(client, components, ct);

            // Nothing readable means the findings below describe nothing. Publishing them would
            // clear the board and read as all clear, so the last known state is kept instead, the
            // way the Azure DevOps poll already handles a 401.
            bool nothingReadable = snapshot.Unreadable.Count == components.Count && components.Count > 0;

            if (!nothingReadable)
            {
                AppInsightsPolled?.Invoke(snapshot.Findings);
                AppInsightsSuppressed?.Invoke(snapshot.Ignored);
                _appInsightsLastPolled = DateTimeOffset.UtcNow;

                if (snapshot.NewFindings.Count > 0)
                    NewServiceFindingsDetected?.Invoke(snapshot.NewFindings);
            }

            // Last, so an unreadable resource has the final say on the source's state rather than
            // being overwritten by the "connected" a partial poll would otherwise leave behind.
            AppInsightsUnreadable?.Invoke(snapshot.Unreadable);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppInsightsFailed?.Invoke(ex.Message);
        }
        finally
        {
            _appInsightsLock.Release();
        }
    }

    private async Task PollAzureDevOpsOnceAsync(CancellationToken ct = default)
    {
        if (!_settings.AdoEnabled || _client == null || string.IsNullOrEmpty(_myUserId))
        {
            // The deploy is read through Azure DevOps, so without it no deploy is known, and it
            // is read afresh when it is back.
            LatestDeploy = null;
            _deployReadFor = "";
            return;
        }
        if (!await _pollLock.WaitAsync(0, ct)) return;

        try
        {
            StatusChanged?.Invoke("Refreshing…");

            var (prSnap, buildSnap) = await PollAzureDevOpsAsync(ct);

            // Auth failure during this poll: snapshots are empty stubs from 401 responses.
            // Skip PollCompleted (would wipe the last-known UI state) and the "all clear"
            // status line (would overwrite the error banner). The loop terminates after.
            if (_authFailed) return;

            // Raise new-item events, one per source rather than one per item
            if (prSnap.NewReviewPrs.Count > 0)
                NewPullRequestsDetected?.Invoke(prSnap.NewReviewPrs);
            if (buildSnap.NewFailures.Count > 0)
                NewBuildFailuresDetected?.Invoke(buildSnap.NewFailures);

            PollCompleted?.Invoke(new PollResult
            {
                ReviewPrs = prSnap.ReviewPrs,
                UnstaffedPrs = prSnap.UnstaffedPrs,
                StaffedMyPrs = prSnap.StaffedMyPrs,
                UserId = _myUserId,
                MyFailedBuilds = buildSnap.MyFailedBuilds,
                WatchedPipelineFailures = buildSnap.WatchedPipelineFailures,
            });

            // Combined status summary
            var status = _prMonitor.GetStatusParts(prSnap);
            var buildStatus = _buildMonitor.GetStatusParts(buildSnap);
            var combined = status.ToString();
            var buildPart = buildStatus.ToString();
            if (buildPart != "all clear")
                combined = combined == "all clear" ? buildPart : $"{combined}, {buildPart}";
            StatusChanged?.Invoke($"Last updated: {DateTime.Now:HH:mm}  ·  {combined}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Poll error: {ex.Message}");
        }
        finally
        {
            _pollLock.Release();
        }
    }

    private async Task<(PrMonitor.PrSnapshot Prs, BuildMonitor.BuildSnapshot Builds)>
        PollAzureDevOpsAsync(CancellationToken ct)
    {
        // First and on its own, so a failing pull request or build read does not leave the
        // server line naming an old deploy.
        await ReadDeployAsync(ct);
        var prs = await _prMonitor.PollAsync(_client!, _myUserId, ct);
        var builds = await _buildMonitor.PollAsync(_client!, _myUserId, _settings, ct);
        return (prs, builds);
    }

    /// <summary>
    /// Polls Sentry in isolation. A failure here reports itself and returns null rather than
    /// throwing, so it cannot take the Azure DevOps half of the poll down with it.
    /// </summary>
    private async Task<SentryMonitor.SentrySnapshot?> PollSentryOnceAsync(CancellationToken ct = default)
    {
        if (!_settings.SentryEnabled || _sentry is null) return null;
        if (!await _sentryLock.WaitAsync(0, ct)) return null;

        try
        {
            var snapshot = await _sentryMonitor.PollAsync(_sentry, _settings, ct);

            // Show the issues straight away the first time, while there is nothing better on
            // screen. Enrichment then takes many requests and changes these very objects, so the
            // window is handed copies it can read while that happens. Once an enriched list is
            // up, a half-made one would only make the strip and the ranking flicker.
            if (!_sentryEnrichedPosted)
                SentryPolled?.Invoke([.. snapshot.Issues.Select(i => i.Copy())], snapshot.IsComplete, false);

            SentryAlerts alerts = new(snapshot.NewIssues, snapshot.Regressions, snapshot.Escalations);
            if (alerts.Total > 0) SentryAlertsDetected?.Invoke(alerts);

            // The lens first, so the details that follow can go first to the crashes that could
            // turn the strip red, whose notes decide whether anyone is on them.
            await _sentryMonitor.EnrichCurrentReleasesAsync(_sentry, _settings, snapshot.Issues, ct);
            await _sentryMonitor.EnrichReleasesAsync(
                _sentry, _settings.SentryOrganization, snapshot.Issues, ct);
            await _fixResolver.ResolveAsync(_settings.AdoEnabled ? _client : null, _settings, snapshot.Issues, ct);
            SentryMonitor.LinkRegroupings(snapshot.Issues);

            await _sentryMonitor.ReadActiveUsersAsync(_sentry, _settings, ct);
            _sentryMonitor.PublishCurrentReleases();
            SentryPolled?.Invoke(snapshot.Issues, snapshot.IsComplete, true);
            _sentryEnrichedPosted = true;
            _sentryLastPolled = DateTimeOffset.UtcNow;
            return snapshot;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SentryFailed?.Invoke($"Sentry poll failed: {ex.Message}");
            return null;
        }
        finally
        {
            _sentryLock.Release();
        }
    }

    /// <summary>
    /// Replaces stored resource names with their full ARM ids, so portal links work without the
    /// user having to reselect anything. Failure here is not worth reporting: the watch still
    /// works, only the link is missing.
    /// </summary>
    private async Task UpgradeWatchedResourcesAsync(AppInsightsApiClient client, CancellationToken ct)
    {
        try
        {
            var known = await client.GetComponentsAsync(ct);
            var byAppId = known.ToDictionary(c => c.AppId, c => c.ResourceId);
            var changed = false;

            foreach (var appId in _settings.WatchedAppInsights.Keys.ToList())
            {
                if (AppSettings.ResourceIdOf(_settings.WatchedAppInsights[appId]).Length > 0) continue;
                if (!byAppId.TryGetValue(appId, out var resourceId) || resourceId.Length == 0) continue;

                _settings.WatchedAppInsights[appId] = resourceId;
                changed = true;
            }

            if (changed)
            {
                _settings.Save();
                Log.Info("Filled in Azure resource ids for the watched Application Insights resources.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error($"Could not resolve resource ids: {ex.Message}");
        }
    }

    /// <summary>Runs one source on its own schedule until the service stops.</summary>
    private async Task LoopAsync(
        Func<CancellationToken, Task> poll, Func<int> intervalMinutes, CancellationToken ct)
    {
        bool first = true;

        // Only the service stopping ends a loop. Anything else, a cancellation included, is
        // reported and the source is polled again on schedule: a loop that ends here goes quiet
        // for as long as the app keeps running.
        while (!ct.IsCancellationRequested && !_authFailed)
        {
            try
            {
                if (!first) await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, intervalMinutes())), ct);
                first = false;
                await poll(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Log.Error($"Poll error: {ex.GetType().Name}: {ex.Message}");
                ErrorOccurred?.Invoke($"Poll error: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _pollLock.Dispose();
        _sentryLock.Dispose();
        _appInsightsLock.Dispose();
    }
}
