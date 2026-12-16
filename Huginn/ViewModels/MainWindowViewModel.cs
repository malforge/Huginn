using System;
using System.Collections.Generic;
using System.IO;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Huginn.Models;
using Huginn.Services;
using Huginn.Services.Agent;
using Huginn.Services.Updates;

namespace Huginn.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    private readonly AppSettings _settings;
    private PollingService? _poller;
    private IBadgeService? _badge;
    private readonly INotificationService _notifications;
    private readonly IAutoStartService _autoStart;

    /// <summary>
    /// Shared settings instance, used by the View for window state persistence.
    /// </summary>
    public AppSettings Settings => _settings;

    // Priority-ordered sections
    public ObservableCollection<PullRequestItem> ReadyToMergePrs { get; } = [];
    public ObservableCollection<PullRequestItem> FailedValidationPrs { get; } = [];
    public ObservableCollection<PullRequestItem> UnstaffedPrs { get; } = [];
    public ObservableCollection<PullRequestItem> AutoCompleteOffPrs { get; } = [];
    public ObservableCollection<PullRequestItem> ReadyToReviewPrs { get; } = [];
    public ObservableCollection<PullRequestItem> MyActivePrs { get; } = [];
    public ObservableCollection<BuildItem> FailedBuilds { get; } = [];
    public ObservableCollection<BuildItem> RetryingBuilds { get; } = [];
    public ObservableCollection<PullRequestItem> AcknowledgedPrs { get; } = [];
    public ObservableCollection<BuildItem> AcknowledgedBuilds { get; } = [];
    /// <summary>
    /// Crashes and service findings are unbounded, so only the raised ones are listed. The rest
    /// is one summary line per project or resource, which is a fixed height whatever the volume.
    /// </summary>
    public ObservableCollection<SentryIssueItem> CrashActions { get; } = [];

    /// <summary>The biggest crashes not already raised, by whichever ranking is chosen.</summary>
    public ObservableCollection<SentryIssueItem> TopCrashes { get; } = [];

    /// <summary>
    /// Crashes no current release has had this week, ranked like the rest. Kept, because an old
    /// install still crashing is a person still crashing, but below and folded away, because
    /// the shipped app no longer does it.
    /// </summary>
    public ObservableCollection<SentryIssueItem> OlderReleaseCrashes { get; } = [];

    public string OlderReleaseCrashesHeading =>
        $"ONLY ON OLDER RELEASES THIS WEEK · {OlderReleaseCrashes.Count}";

    /// <summary>The biggest warning and info issues, kept apart so they never outrank a crash.</summary>
    public ObservableCollection<SentryIssueItem> TopReports { get; } = [];

    /// <summary>Each current release judged, worst first: the "now" strip at the top of the window.</summary>
    public ObservableCollection<ReleaseTile> ReleaseTiles { get; } = [];

    /// <summary>The server judged against its newest deploy. Null until Application Insights has been read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServerTile))]
    private ServerTile? _serverTile;

    public bool HasServerTile => ServerTile is not null;

    /// <summary>The worst level across the strip, which also colors the taskbar badge.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverallLabel))]
    [NotifyPropertyChangedFor(nameof(IsOverallRed))]
    [NotifyPropertyChangedFor(nameof(IsOverallAmber))]
    private HealthLevel _overallLevel;

    /// <summary>Why the strip is the color it is, in one phrase.</summary>
    [ObservableProperty] private string _overallDetail = "Reading the current releases…";

    public string OverallLabel => OverallLevel switch
    {
        HealthLevel.Red => "ACT NOW",
        HealthLevel.Amber => "WATCH",
        _ => "ALL CLEAR",
    };

    /// <summary>
    /// Height the strip's lines take before they arrive: as many as it last showed. They come in
    /// after the first polls, and without it everything below would move down when they do.
    /// </summary>
    [ObservableProperty] private double _nowStripLinesHeight;

    /// <summary>People per day as each source counts them, for the chart beside the strip.</summary>
    [ObservableProperty]
    private IReadOnlyList<ActiveUsers> _activeUsers = [];


    /// <summary>The exact counts behind the chart, one row per line, for its tooltip.</summary>
    public ObservableCollection<ActiveUsersRow> ActiveUsersRows { get; } = [];

    /// <summary>One line of the strip, at its font size and padding.</summary>
    private const double NowStripLineHeight = 18;

    public bool IsOverallRed => OverallLevel == HealthLevel.Red;

    public bool IsOverallAmber => OverallLevel == HealthLevel.Amber;

    /// <summary>
    /// The level last judged, so a toast goes out on turning red rather than on every poll while
    /// red. Null until the first judgement, which the strip shows without a toast, the way the
    /// first poll of a source takes a baseline rather than announcing it.
    /// </summary>
    private HealthLevel? _announcedLevel;
    public ObservableCollection<SourceSummary> CrashSummaries { get; } = [];

    public ObservableCollection<ServiceFinding> ServiceActions { get; } = [];

    /// <summary>Findings that have stopped failing, folded below the sections rather than ranked in them.</summary>
    public ObservableCollection<ServiceFinding> StoppedFindings { get; } = [];

    public string StoppedFindingsHeading =>
        $"STOPPED FAILING · QUIET LONGER THAN USUAL · {StoppedFindings.Count}";

    /// <summary>The findings by kind, most severe kind first, each ranked as its heading says.</summary>
    public IReadOnlyList<ServiceSection> ServiceSections { get; } =
    [
        new() { Kind = FindingKind.FailureRate, Heading = "FAILING ROUTES · MOST FAILED CALLS" },
        new() { Kind = FindingKind.NoTraffic, Heading = "SILENT RESOURCES · NO REQUESTS IN THE WINDOW" },
        new() { Kind = FindingKind.Dependency, Heading = "FAILING DEPENDENCIES · MOST FAILED CALLS" },
        new() { Kind = FindingKind.Exception, Heading = "EXCEPTIONS OUTSIDE A FAILED REQUEST · MOST THROWN" },
        new() { Kind = FindingKind.Latency, Heading = "SLOW ROUTES · SLOWEST AT P95" },
    ];

    /// <summary>
    /// What the rules kept off the board, so a filter cannot hide something without saying so.
    /// </summary>
    public ObservableCollection<IgnoredSubject> SuppressedSubjects { get; } = [];

    /// <summary>Watched resources the last poll could not read, so the board is incomplete.</summary>
    public ObservableCollection<UnreadableResource> UnreadableResources { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnreadable))]
    private int _unreadableCount;

    public bool HasUnreadable => UnreadableCount > 0;

    /// <summary>One line naming what could not be checked, shown above the findings.</summary>
    [ObservableProperty]
    private string _unreadableSummary = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSuppressed))]
    [NotifyPropertyChangedFor(nameof(SuppressedLink))]
    private int _suppressedCount;

    public bool HasSuppressed => SuppressedCount > 0;

    public string SuppressedLink => string.Create(System.Globalization.CultureInfo.GetCultureInfo("en-US"), $"{SuppressedCount:N0} held back →");

    [ObservableProperty]
    private string _suppressedSummary = "Nothing checked yet.";

    /// <summary>The patterns the user has added, shown so they can be taken away again.</summary>
    public ObservableCollection<string> IgnoredPatterns { get; } = [];

    /// <summary>Subjects promoted past every suppression rule.</summary>
    public ObservableCollection<string> AlwaysShownSubjects { get; } = [];
    public ObservableCollection<SourceSummary> ServiceSummaries { get; } = [];

    [ObservableProperty] private bool _showMutedCrashes;

    /// <summary>Ranks the crash list over all time; otherwise over the last fortnight.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RankCrashesByRecent))]
    [NotifyPropertyChangedFor(nameof(TopCrashesHeading))]
    [NotifyPropertyChangedFor(nameof(TopReportsHeading))]
    private bool _rankCrashesByAllTime;

    /// <summary>What the top list is ranked by, in words, so "top" never has to be guessed.</summary>
    private string RankedBy => RankCrashesByAllTime
        ? "most users since first seen"
        : _hasReleaseLens
            ? "most users on the current release"
            : $"most users in the last {SentryIssueItem.RecentWindow}";

    /// <summary>At least one issue was judged against a current release, so "now" means the shipped app.</summary>
    private bool _hasReleaseLens;

    public string TopCrashesHeading => $"CRASHES WITH THE {RankedBy.ToUpperInvariant()}";

    public string TopReportsHeading => $"WARNINGS AND INFO, NOT CRASHES · {RankedBy.ToUpperInvariant()}";

    /// <summary>
    /// The other half of the ranking switch. A press on the half already chosen leaves it chosen,
    /// rather than flipping to the other, so the switch only ever moves where it was pressed.
    /// </summary>
    public bool RankCrashesByRecent
    {
        get => !RankCrashesByAllTime;
        set
        {
            if (value) RankCrashesByAllTime = false;
            else OnPropertyChanged();
        }
    }
    [ObservableProperty] private bool _showMutedServices;
    [ObservableProperty] private int _mutedCrashCount;
    [ObservableProperty] private int _mutedServiceCount;
    [ObservableProperty] private bool _hasMutedCrashes;
    [ObservableProperty] private bool _hasMutedServices;

    /// <summary>Health of every source, in the order they appear in settings.</summary>
    public ObservableCollection<ConnectionStatus> Connections { get; } = [];

    public ConnectionStatus AdoStatus { get; } =
        new() { Kind = ConnectionKind.AzureDevOps, Title = "Azure DevOps" };

    public ConnectionStatus SentryStatus { get; } =
        new() { Kind = ConnectionKind.Sentry, Title = "Sentry" };

    public ConnectionStatus AppInsightsStatus { get; } =
        new() { Kind = ConnectionKind.AppInsights, Title = "Application Insights" };

    [ObservableProperty] private string _statusText = "Not connected";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnectionError))]
    private string? _connectionError;
    public bool HasConnectionError => !string.IsNullOrEmpty(ConnectionError);
    [ObservableProperty] private bool _hasReadyToMerge;
    [ObservableProperty] private bool _hasFailedValidation;
    [ObservableProperty] private bool _hasUnstaffedPrs;
    [ObservableProperty] private bool _hasAutoCompleteOffPrs;
    [ObservableProperty] private bool _hasMyActivePrs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReviewSection))]
    private bool _hasReadyToReview;

    /// <summary>
    /// The review heading earns its space when there is something to review, or something hidden
    /// behind the approved toggle. Otherwise it is a title over nothing.
    /// </summary>
    public bool HasReviewSection => HasReadyToReview || HasHiddenApproved;
    [ObservableProperty] private bool _hasFailedBuilds;
    [ObservableProperty] private bool _hasRetryingBuilds;
    [ObservableProperty] private bool _hasAcknowledged;
    [ObservableProperty] private bool _isSettingsVisible;

    /// <summary>
    /// The pane given most of the window, the rest shrunk to slivers, or none when they share it
    /// evenly. Kept across restarts, like the window's own size.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAdoFocused))]
    [NotifyPropertyChangedFor(nameof(IsSentryFocused))]
    [NotifyPropertyChangedFor(nameof(IsServicesFocused))]
    private PaneKind _focusedPane;

    public bool IsAdoFocused => FocusedPane == PaneKind.AzureDevOps;
    public bool IsSentryFocused => FocusedPane == PaneKind.Sentry;
    public bool IsServicesFocused => FocusedPane == PaneKind.Services;

    partial void OnFocusedPaneChanged(PaneKind value)
    {
        _settings.FocusedPane = value;
        _settings.Save();
    }

    /// <summary>Gives a pane focus, or hands the room back evenly when it already has it.</summary>
    [RelayCommand]
    private void FocusPane(PaneKind pane) => FocusedPane = FocusedPane == pane ? PaneKind.None : pane;

    [RelayCommand]
    private void RestorePanes() => FocusedPane = PaneKind.None;

    // What each pane is holding, shown on its sliver while another has focus. Empty for none, so a
    // quiet pane's sliver carries no number to read.
    [ObservableProperty] private string _adoSliverCount = "";
    [ObservableProperty] private string _sentrySliverCount = "";
    [ObservableProperty] private string _servicesSliverCount = "";

    private static string SliverCount(int count) => count == 0 ? "" : count.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("en-US"));

    // A pane with nothing in it is ambiguous: quiet, never run, or quietly broken. Each one
    // therefore says when it last managed to look.
    [ObservableProperty] private string _adoPaneStatus = "not checked yet";
    [ObservableProperty] private string _sentryPaneStatus = "not checked yet";
    [ObservableProperty] private string _servicePaneStatus = "not checked yet";

    private DateTimeOffset? _adoLastPolled;
    private DateTimeOffset? _sentryLastPolled;
    private DateTimeOffset? _serviceLastPolled;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _showApproved;
    [ObservableProperty] private bool _updateAvailable;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHiddenApproved))]
    [NotifyPropertyChangedFor(nameof(HasReviewSection))]
    private int _hiddenApprovedCount;
    public bool HasHiddenApproved => HiddenApprovedCount > 0;

    // Settings fields
    [ObservableProperty] private string _organization = "";
    [ObservableProperty] private string _project = "";
    [ObservableProperty] private string _pat = "";
    [ObservableProperty] private string _sentryOrganization = "";

    /// <summary>The branch releases ship from, which decides when a merged fix counts as released.</summary>
    [ObservableProperty] private string _sentryReleasedBranch = "";

    /// <summary>The Sentry environment the shipped app reports as, or empty for all.</summary>
    [ObservableProperty] private string _sentryEnvironment = "";

    /// <summary>"None", then the days of the week, for the cut day picker.</summary>
    public IReadOnlyList<string> CutDayChoices { get; } =
        ["None", .. Enum.GetValues<DayOfWeek>().Skip(1).Append(DayOfWeek.Sunday).Select(d => d.ToString())];

    /// <summary>The day releases are cut on, as picked, or "None".</summary>
    [ObservableProperty] private string _selectedCutDay = "None";

    /// <summary>The repository whose tags mark a server deploy.</summary>
    [ObservableProperty] private string _deployRepository = "";

    /// <summary>The deploy tag prefixes, comma separated as typed.</summary>
    [ObservableProperty] private string _deployTagPrefixesText = "";

    /// <summary>The server's exact gauge of people who logged in, if it emits one.</summary>
    [ObservableProperty] private string _activeUsersMetric = "";

    /// <summary>Result codes that mean the caller gave up, comma separated as typed.</summary>
    [ObservableProperty] private string _callerGaveUpCodesText = "";
    [ObservableProperty] private string _sentryRegionUrl = "";
    [ObservableProperty] private string _sentryToken = "";
    [ObservableProperty] private string _appInsightsTenantId = "";
    [ObservableProperty] private string _appInsightsClientId = "";
    [ObservableProperty] private string _appInsightsAccount = "";
    /// <summary>How far back the service rules look, as a handful of familiar spans.</summary>
    public IReadOnlyList<WindowChoice> WindowChoices { get; } =
        [.. AppSettings.AppInsightsWindowChoices.Select(WindowChoice.For)];

    [ObservableProperty] private WindowChoice? _selectedWindow;
    [ObservableProperty] private bool _monitorMyBuilds;
    [ObservableProperty] private bool _autoStartEnabled;

    /// <summary>Whether the portal explainer is shown before a finding opens in the browser.</summary>
    [ObservableProperty] private bool _explainPortalView;

    // Whether each source may interrupt. Read straight from these rather than from settings, so a
    // switch takes effect the moment it is changed rather than when the panel closes.
    [ObservableProperty] private bool _notifyPullRequests;
    [ObservableProperty] private bool _notifyBuilds;
    [ObservableProperty] private bool _notifyCrashes;
    [ObservableProperty] private bool _notifyServices;

    /// <summary>
    /// Whether each source is used. Applied as soon as it is ticked rather than when settings
    /// close, so its pane comes and goes with the box.
    /// </summary>
    [ObservableProperty] private bool _adoEnabled;

    /// <inheritdoc cref="AdoEnabled"/>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNowStripVisible))]
    private bool _sentryEnabled;

    /// <inheritdoc cref="AdoEnabled"/>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNowStripVisible))]
    private bool _appInsightsEnabled;

    /// <summary>Panes for the sources in use. A source turned off has nothing to show.</summary>
    public int VisiblePaneCount => (AdoEnabled ? 1 : 0) + (SentryEnabled ? 1 : 0) + (AppInsightsEnabled ? 1 : 0);

    public bool HasNoSources => VisiblePaneCount == 0;

    /// <summary>Focus means something only with another pane to take room from.</summary>
    public bool CanFocusPanes => VisiblePaneCount > 1;

    /// <summary>Whether the portal explainer is on screen right now.</summary>
    [ObservableProperty] private bool _isPortalHintVisible;

    /// <summary>The explainer’s own "do not show this again", applied only if the user goes on to open.</summary>
    [ObservableProperty] private bool _portalHintDismissed;

    /// <summary>The subject named in the explainer, so it is clear which finding is about to open.</summary>
    [ObservableProperty] private string _portalHintSubject = "";

    /// <summary>The finding waiting behind the explainer.</summary>
    private ServiceFinding? _pendingPortalFinding;

    /// <summary>The section of settings on show. Everything else is one click away, not nested.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAdoPage))]
    [NotifyPropertyChangedFor(nameof(IsSentryPage))]
    [NotifyPropertyChangedFor(nameof(IsAppInsightsPage))]
    [NotifyPropertyChangedFor(nameof(IsHeldBackPage))]
    [NotifyPropertyChangedFor(nameof(IsAgentsPage))]
    [NotifyPropertyChangedFor(nameof(IsUpdatesPage))]
    [NotifyPropertyChangedFor(nameof(IsGeneralPage))]
    private SettingsPage _selectedSettingsPage;

    public bool IsAdoPage => SelectedSettingsPage == SettingsPage.AzureDevOps;

    public bool IsSentryPage => SelectedSettingsPage == SettingsPage.Sentry;

    public bool IsAppInsightsPage => SelectedSettingsPage == SettingsPage.AppInsights;

    public bool IsHeldBackPage => SelectedSettingsPage == SettingsPage.HeldBack;

    public bool IsAgentsPage => SelectedSettingsPage == SettingsPage.Agents;

    public bool IsUpdatesPage => SelectedSettingsPage == SettingsPage.Updates;

    public bool IsGeneralPage => SelectedSettingsPage == SettingsPage.General;

    // Policies a ready pull request may still wait on
    public ObservableCollection<SelectablePolicy> ReadyPolicyChoices { get; } = [];
    [ObservableProperty] private string _readyPolicyStatus = "";

    // Pipeline picker
    public ObservableCollection<SelectablePipeline> AvailablePipelines { get; } = [];
    public ObservableCollection<SelectablePipeline> FilteredPipelines { get; } = [];
    [ObservableProperty] private bool _isLoadingPipelines;
    [ObservableProperty] private string _pipelinePickerStatus = "";
    [ObservableProperty] private string _pipelinePickerTooltip = "";
    [ObservableProperty] private string _pipelineFilter = "";

    // Sentry project picker
    public ObservableCollection<SelectableSentryProject> AvailableSentryProjects { get; } = [];
    [ObservableProperty] private bool _isLoadingSentryProjects;
    [ObservableProperty] private string _sentryProjectPickerStatus = "";

    // Application Insights component picker
    public ObservableCollection<SelectableComponent> AvailableComponents { get; } = [];
    public ObservableCollection<SelectableComponent> FilteredComponents { get; } = [];
    [ObservableProperty] private bool _isLoadingComponents;
    [ObservableProperty] private string _componentPickerStatus = "";
    [ObservableProperty] private string _componentFilter = "";

    // Cached data for re-categorization on filter change
    private PollResult? _lastPollResult;

    /// <summary>
    /// Sentry publishes separately from the Azure DevOps poll, so its last result is held here
    /// rather than on PollResult. Either source can repaint without waiting for the other.
    /// </summary>
    private List<SentryIssueItem> _lastSentryIssues = [];

    /// <summary>Application Insights publishes on its own cadence, so it keeps its own result.</summary>
    private List<ServiceFinding> _lastFindings = [];

    /// <summary>What the last poll held back, for the settings view and the agent snapshot.</summary>
    private List<IgnoredSubject> _lastSuppressed = [];

    /// <summary>Watches for an agent asking Huginn to poll now.</summary>
    private FileSystemWatcher? _refreshRequests;
    private FileSystemWatcher? _investigationRequests;

    public MainWindowViewModel(AppSettings settings, INotificationService notifications)
    {
        _settings = settings;
        _notifications = notifications;
        _autoStart = PlatformFactory.CreateAutoStartService();
        ShowConnectionFields();
        Pat = _settings.GetPat() ?? "";
        SentryToken = _settings.GetSentryToken() ?? "";
        MonitorMyBuilds = _settings.MonitorMyBuilds;
        ExplainPortalView = _settings.ExplainPortalView;
        NotifyPullRequests = _settings.NotifyPullRequests;
        NotifyBuilds = _settings.NotifyBuilds;
        NotifyCrashes = _settings.NotifyCrashes;
        NotifyServices = _settings.NotifyServices;
        RankCrashesByAllTime = _settings.RankSentryByAllTime;
        // Read without going through the change handler, which registers whichever copy is
        // running. Only the person turning it on decides which copy starts at sign-in.
#pragma warning disable MVVMTK0034
        _autoStartEnabled = _autoStart.IsEnabled;

        // Read without their change handlers too, which reconnect.
        _adoEnabled = _settings.AdoEnabled;
        _sentryEnabled = _settings.SentryEnabled;
        _appInsightsEnabled = _settings.AppInsightsEnabled;
        _focusedPane = _settings.FocusedPane;
#pragma warning restore MVVMTK0034
        AdoStatus.IsEnabled = AdoEnabled;
        SentryStatus.IsEnabled = SentryEnabled;
        AppInsightsStatus.IsEnabled = AppInsightsEnabled;

        UpdateService.Instance.PropertyChanged += OnUpdateServicePropertyChanged;
        UpdateService.Instance.StartPolling();

        WatchForRefreshRequests();
        WatchForInvestigationRequests();
        RefreshIgnoredPatterns();
        RefreshAlwaysShown();
        _ = RefreshAgentRegistrationAsync();
        if (App.AgentEndpoint != null) App.AgentEndpoint.Changed += OnAgentEndpointChanged;

        Connections.Add(AdoStatus);
        Connections.Add(SentryStatus);
        Connections.Add(AppInsightsStatus);
        foreach (var connection in Connections)
        {
            connection.PropertyChanged += (_, _) =>
            {
                RefreshConnectionBanner();
                RefreshPaneStatuses();
            };
        }

        if (_settings.IsSentryConfigured)
            SentryStatus.Set(ConnectionState.Connected, "Configured, not yet polled");
        else if (_settings.HasSentryCredentials)
            SentryStatus.Set(ConnectionState.NotConfigured, "No projects selected");

        if (AppInsightsEnabled) _ = ResumeAzureSignInAsync();

        // Every source that is on starts, whether or not Azure DevOps is set up yet.
        _ = ConnectAsync();
        if (AdoEnabled && !_settings.IsAdoConfigured) OpenSettingsOn(PageNeedingAttention());

        RefreshConnectionBanner();
    }

    private void OnUpdateServicePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Every property on UpdateService can shift one or more of the derived
        // labels below, so just re-raise the lot rather than tracking which
        // depends on which.
        UpdateAvailable = UpdateService.Instance.State == UpdateState.UpdateReady;
        OnPropertyChanged(nameof(CurrentVersionText));
        OnPropertyChanged(nameof(UpdateStatusLabel));
        OnPropertyChanged(nameof(UpdateStatusText));
        OnPropertyChanged(nameof(CanCheckForUpdates));
        OnPropertyChanged(nameof(ReleaseNotesText));
    }

    public string CurrentVersionText => $"v{UpdateService.Instance.CurrentVersion}";

    public string UpdateStatusLabel => UpdateService.Instance.State switch
    {
        UpdateState.UpdateReady => $"Update ready: v{UpdateService.Instance.AvailableVersion}",
        UpdateState.Checking => "Checking for updates…",
        UpdateState.Failed => "Update check failed",
        UpdateState.UpToDate => "Up to date",
        _ => "Updates",
    };

    public string UpdateStatusText
    {
        get
        {
            if (!UpdateService.Instance.CanUpdate)
                return "Auto-update is only active in installed builds. This is a dev/local-publish build, so updates won't apply here. Install from a GitHub Release to enable.";
            return UpdateService.Instance.State switch
            {
                UpdateState.Idle => "Huginn checks for new versions on launch and every 30 minutes thereafter.",
                UpdateState.Checking => "Talking to GitHub…",
                UpdateState.UpToDate => "You're on the latest version. Huginn rechecks every 30 minutes.",
                UpdateState.UpdateReady => $"v{UpdateService.Instance.AvailableVersion} has been downloaded and will install the next time you launch Huginn, or click Restart now to do it immediately.",
                UpdateState.Failed => UpdateService.Instance.ErrorMessage ?? "Last check failed. Will retry on the next interval.",
                _ => string.Empty,
            };
        }
    }

    public bool CanCheckForUpdates =>
        UpdateService.Instance.CanUpdate && UpdateService.Instance.State != UpdateState.Checking;

    public string ReleaseNotesText =>
        UpdateService.Instance.ReleaseNotesMarkdown ?? "Loading release notes…";

    [RelayCommand]
    private Task CheckForUpdates() => UpdateService.Instance.CheckAsync();

    /// <summary>
    /// Called from the view once the window HWND is available.
    /// </summary>
    public void InitializeTaskbarBadge(IntPtr hwnd)
    {
        _badge = PlatformFactory.CreateBadgeService();
        _badge.Initialize(hwnd);
    }

    [RelayCommand]
    private void ToggleSettings()
    {
        if (IsSettingsVisible)
        {
            CloseSettings();
            return;
        }

        OpenSettingsOn(PageNeedingAttention());
    }

    /// <summary>Switches sections without disturbing the edits already in the panel.</summary>
    [RelayCommand]
    private void ShowSettingsPage(SettingsPage page) => SelectedSettingsPage = page;

    /// <summary>
    /// Shows one section of settings, opening the panel if it is closed. The fingerprint is taken
    /// on the way in and only then: retaking it on an already-open panel would swallow an edit
    /// made before the jump, and the reconnect with it.
    /// </summary>
    private void OpenSettingsOn(SettingsPage page)
    {
        SelectedSettingsPage = page;
        if (IsSettingsVisible) return;

        IsSettingsVisible = true;
        _settingsOnOpen = ConnectionFingerprint();
        ShowReadyPolicies(_settings.ReadyMayWaitOn, []);
        _ = LoadPipelinesAsync();
        _ = LoadReadyPoliciesAsync();
        _ = LoadSentryProjectsAsync();
    }

    /// <summary>
    /// Everything typed into settings is committed when the panel closes. Leaving edits to an
    /// explicit save is how a credential that can only be copied once gets lost.
    /// </summary>
    public void CloseSettings()
    {
        IsSettingsVisible = false;
        CommitSettings();
    }

    /// <summary>Writes the settings out, reconnecting when the connection details have moved.</summary>
    public void CommitSettings()
    {
        var before = _settingsOnOpen;
        SaveAllConnections();
        _settingsOnOpen = ConnectionFingerprint();

        if (before is not null && before != _settingsOnOpen)
            _ = ConnectAsync();
    }

    private string? _settingsOnOpen;

    /// <summary>Identifies the connection details, so a reconnect only happens when they change.</summary>
    private string ConnectionFingerprint() => string.Join(
        '\u001f',
        Organization?.Trim(), Project?.Trim(), Pat?.Trim(),
        SentryOrganization?.Trim(), SentryRegionUrl?.Trim(), SentryToken?.Trim(),
        AppInsightsTenantId?.Trim(), AppInsightsClientId?.Trim());

    /// <summary>Fills the settings fields that are typed or picked from what is saved.</summary>
    private void ShowConnectionFields()
    {
        Organization = _settings.Organization;
        Project = _settings.Project;
        SentryOrganization = _settings.SentryOrganization;
        SentryReleasedBranch = _settings.SentryReleasedBranch;
        DeployRepository = _settings.DeployRepository;
        SelectedCutDay = _settings.SentryReleaseCutDay?.ToString() ?? "None";
        SentryEnvironment = _settings.SentryEnvironment;
        DeployTagPrefixesText = string.Join(", ", _settings.DeployTagPrefixes);
        CallerGaveUpCodesText = string.Join(", ", _settings.CallerGaveUpCodes);
        ActiveUsersMetric = _settings.ActiveUsersMetric;
        SentryRegionUrl = _settings.SentryRegionUrl;
        AppInsightsTenantId = _settings.AppInsightsTenantId;
        AppInsightsClientId = _settings.AppInsightsClientId;
        SelectedWindow = WindowChoices.FirstOrDefault(w => w.Minutes == _settings.AppInsightsWindowMinutes)
                         ?? WindowChoices[0];
    }

    // Sharing settings with colleagues
    [ObservableProperty] private string _shareStatus = "";
    [ObservableProperty] private bool _hasPendingImport;
    public ObservableCollection<TeamSettingChange> PendingImportChanges { get; } = [];
    private TeamSettings? _pendingImport;

    private const string TeamSettingsFileName = "huginn-team-settings.json";

    private static readonly FilePickerFileType TeamSettingsFileType = new("Huginn settings") { Patterns = ["*.json"] };

    private static IStorageProvider? StorageProvider =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.MainWindow?.StorageProvider
            : null;

    /// <summary>The team settings as they stand, with whatever is typed in settings committed first.</summary>
    private string TeamSettingsJson()
    {
        SaveAllConnections();
        return TeamSettings.From(_settings).ToJson();
    }

    [RelayCommand]
    private async Task CopyTeamSettingsAsync()
    {
        await CopyTextAsync(TeamSettingsJson());
        ShareStatus = "Copied. A colleague pastes it under Settings, General, Import from clipboard.";
    }

    [RelayCommand]
    private async Task SaveTeamSettingsAsync()
    {
        if (StorageProvider is not { } storage) return;
        try
        {
            IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save Huginn settings",
                SuggestedFileName = TeamSettingsFileName,
                DefaultExtension = "json",
                FileTypeChoices = [TeamSettingsFileType],
            });
            if (file is null) return;

            await using Stream stream = await file.OpenWriteAsync();
            await using StreamWriter writer = new(stream);
            await writer.WriteAsync(TeamSettingsJson());
            ShareStatus = $"Saved as {file.Name}.";
        }
        catch (Exception ex)
        {
            ShareStatus = $"Could not save the settings: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ImportTeamSettingsFromClipboardAsync()
    {
        string? text = null;
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow?.Clipboard is { } clipboard)
        {
            try
            {
                text = await clipboard.TryGetTextAsync();
            }
            catch (Exception ex)
            {
                ShareStatus = $"Could not read the clipboard: {ex.Message}";
                return;
            }
        }
        PreviewImport(text ?? "");
    }

    [RelayCommand]
    private async Task ImportTeamSettingsFromFileAsync()
    {
        if (StorageProvider is not { } storage) return;
        try
        {
            IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import Huginn settings",
                AllowMultiple = false,
                FileTypeFilter = [TeamSettingsFileType],
            });
            if (files.Count == 0) return;

            await using Stream stream = await files[0].OpenReadAsync();
            using StreamReader reader = new(stream);
            PreviewImport(await reader.ReadToEndAsync());
        }
        catch (Exception ex)
        {
            ShareStatus = $"Could not read the file: {ex.Message}";
        }
    }

    /// <summary>Shows what an import would change, and holds it until applied or canceled.</summary>
    private void PreviewImport(string text)
    {
        CancelImport();
        if (TeamSettings.Parse(text, out string error) is not { } shared)
        {
            ShareStatus = error;
            return;
        }

        SaveAllConnections();
        IReadOnlyList<TeamSettingChange> changes = shared.ChangesTo(_settings);
        if (changes.Count == 0)
        {
            ShareStatus = "Nothing to change: your settings already match.";
            return;
        }

        foreach (TeamSettingChange change in changes) PendingImportChanges.Add(change);
        _pendingImport = shared;
        HasPendingImport = true;
        ShareStatus = changes.Count == 1 ? "1 setting would change." : $"{changes.Count} settings would change.";
    }

    [RelayCommand]
    private void CancelImport()
    {
        _pendingImport = null;
        PendingImportChanges.Clear();
        HasPendingImport = false;
        ShareStatus = "";
    }

    /// <summary>
    /// Takes the previewed settings and reconnects. The pickers keep their own ticks over what is
    /// saved, so they are emptied: pipelines, policies and Sentry projects are listed again, and the
    /// resources wait for their load button, since listing them can open a sign-in.
    /// </summary>
    [RelayCommand]
    private void ApplyImport()
    {
        if (_pendingImport is not { } shared) return;
        int count = PendingImportChanges.Count;

        SaveAllConnections();
        shared.ApplyTo(_settings);
        _settings.Save();

        AvailablePipelines.Clear();
        FilteredPipelines.Clear();
        AvailableSentryProjects.Clear();
        AvailableComponents.Clear();
        FilteredComponents.Clear();
        ComponentPickerStatus = "";
        ShowReadyPolicies(_settings.ReadyMayWaitOn, []);
        ShowConnectionFields();
        RefreshIgnoredPatterns();
        RefreshAlwaysShown();
        _settingsOnOpen = ConnectionFingerprint();

        CancelImport();
        ShareStatus = count == 1 ? "Imported 1 setting." : $"Imported {count} settings.";

        _ = ConnectAsync();
        _ = LoadPipelinesAsync();
        _ = LoadReadyPoliciesAsync();
        _ = LoadSentryProjectsAsync();
        ReportAppInsightsState();
    }

    private void SaveAllConnections()
    {
        SaveAdoConnection();
        SaveSentryConnection();
        SaveAppInsightsConnection();
        _settings.MonitorMyBuilds = MonitorMyBuilds;
        _settings.ExplainPortalView = ExplainPortalView;
        _settings.NotifyPullRequests = NotifyPullRequests;
        _settings.NotifyBuilds = NotifyBuilds;
        _settings.NotifyCrashes = NotifyCrashes;
        _settings.NotifyServices = NotifyServices;

        // Only when the picker actually holds the list. Deriving from an empty collection would
        // silently erase the selection every time the list failed to load.
        if (AvailablePipelines.Count > 0)
        {
            _settings.WatchedPipelineIds = AvailablePipelines
                .Where(p => p.IsSelected).Select(p => p.Id).ToList();
        }

        List<string> mayWaitOn = [.. ReadyPolicyChoices.Where(p => p.IsSelected).Select(p => p.Name)];
        if (!mayWaitOn.SequenceEqual(_settings.ReadyMayWaitOn, StringComparer.OrdinalIgnoreCase))
        {
            _settings.ReadyMayWaitOn = mayWaitOn;
            if (_lastPollResult != null) HandlePollResult(_lastPollResult);
        }

        _settings.Save();
    }

    /// <summary>
    /// The section to land on: whichever source is asking for something, else the first one.
    /// </summary>
    private SettingsPage PageNeedingAttention() =>
        Connections.FirstOrDefault(c => c.NeedsAttention)?.Kind switch
        {
            ConnectionKind.Sentry => SettingsPage.Sentry,
            ConnectionKind.AppInsights => SettingsPage.AppInsights,
            _ => SettingsPage.AzureDevOps,
        };

    /// <summary>
    /// Collapses every unhealthy connection into the single banner slot. Naming at most two keeps
    /// the header a fixed height whatever the number of sources.
    /// </summary>
    private void RefreshConnectionBanner()
    {
        var unhealthy = Connections.Where(c => c.NeedsAttention).ToList();
        ConnectionError = unhealthy.Count switch
        {
            0 => null,
            1 => $"{unhealthy[0].Title}: {unhealthy[0].StateText}.",
            2 => $"{unhealthy[0].Title}: {unhealthy[0].StateText}. "
               + $"{unhealthy[1].Title}: {unhealthy[1].StateText}.",
            _ => $"{unhealthy.Count} connections need attention.",
        };
    }

    partial void OnAdoEnabledChanged(bool value)
    {
        _settings.AdoEnabled = value;
        SwitchSource(AdoStatus, PaneKind.AzureDevOps, value, ClearAzureDevOps);
    }

    partial void OnSentryEnabledChanged(bool value)
    {
        _settings.SentryEnabled = value;
        SwitchSource(SentryStatus, PaneKind.Sentry, value, ClearSentry);
    }

    partial void OnAppInsightsEnabledChanged(bool value)
    {
        _settings.AppInsightsEnabled = value;
        SwitchSource(AppInsightsStatus, PaneKind.Services, value, ClearAppInsights);
        if (value) _ = ResumeAzureSignInAsync();
    }

    /// <summary>
    /// Turns a source on or off. Off forgets what it last showed, so neither its pane, the badge
    /// nor an agent reads a list that is no longer being kept up.
    /// </summary>
    private void SwitchSource(ConnectionStatus status, PaneKind pane, bool on, Action clear)
    {
        status.IsEnabled = on;
        if (!on) clear();

        // A pane that is gone cannot keep focus, and would otherwise take it back unasked when
        // its source is turned on again.
        if (!on && FocusedPane == pane) FocusedPane = PaneKind.None;
        _settings.Save();

        OnPropertyChanged(nameof(VisiblePaneCount));
        OnPropertyChanged(nameof(HasNoSources));
        OnPropertyChanged(nameof(CanFocusPanes));
        RefreshConnectionBanner();
        RefreshPaneStatuses();

        // Either way: a source turned on needs a client, and turning Azure DevOps off may be what
        // lets the others start, when it was the one failing.
        _ = ConnectAsync();
    }

    private void ClearAzureDevOps()
    {
        _lastPollResult = null;
        _adoLastPolled = null;
        ReadyToMergePrs.Clear();
        FailedValidationPrs.Clear();
        UnstaffedPrs.Clear();
        AutoCompleteOffPrs.Clear();
        ReadyToReviewPrs.Clear();
        MyActivePrs.Clear();
        FailedBuilds.Clear();
        RetryingBuilds.Clear();
        AcknowledgedPrs.Clear();
        AcknowledgedBuilds.Clear();
        HasReadyToMerge = false;
        HasFailedValidation = false;
        HasUnstaffedPrs = false;
        HasAutoCompleteOffPrs = false;
        HasMyActivePrs = false;
        HasReadyToReview = false;
        HasFailedBuilds = false;
        HasRetryingBuilds = false;
        HasAcknowledged = false;
        HiddenApprovedCount = 0;
        StatusText = "";
        UpdateBadge();
    }

    private void ClearSentry()
    {
        _lastSentryIssues = [];
        _sentryLastPolled = null;
        _sentryEnriched = false;
        RebuildSentryList();

        // Without a check time the first poll after turning it back on takes a baseline, rather
        // than announcing everything Sentry saw while it was off.
        _settings.SentryCheckedAt = null;
    }

    private void ClearAppInsights()
    {
        _lastFindings = [];
        _lastSuppressed = [];
        _serviceLastPolled = null;
        RebuildServiceGroups();
        Sync(SuppressedSubjects, []);
        SuppressedCount = 0;
        foreach (ServiceSection section in ServiceSections) section.TooFewCount = 0;
        Sync(UnreadableResources, []);
        UnreadableCount = 0;
        UnreadableSummary = "";
    }

    partial void OnPipelineFilterChanged(string value) => ApplyPipelineFilter();

    partial void OnComponentFilterChanged(string value) => ApplyComponentFilter();

    partial void OnAutoStartEnabledChanged(bool value)
    {
        if (value)
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                _autoStart.Enable(exe);
        }
        else
        {
            _autoStart.Disable();
        }
    }

    private void ApplyPipelineFilter()
    {
        FilteredPipelines.Clear();
        var filter = PipelineFilter?.Trim() ?? "";
        foreach (var p in AvailablePipelines)
        {
            if (filter.Length == 0 || p.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                FilteredPipelines.Add(p);
        }
    }

    partial void OnShowApprovedChanged(bool value)
    {
        if (_lastPollResult != null)
            HandlePollResult(_lastPollResult);
    }

    [RelayCommand]
    private Task TestConnectionAsync(ConnectionKind kind) => kind switch
    {
        ConnectionKind.AzureDevOps => TestAzureDevOpsAsync(),
        ConnectionKind.Sentry => TestSentryAsync(),
        ConnectionKind.AppInsights => TestAppInsightsAsync(),
        _ => Task.CompletedTask,
    };

    /// <summary>
    /// Tests what is currently typed into the settings fields rather than what is saved, so the
    /// user can check credentials before committing them.
    /// </summary>
    private Task TestAzureDevOpsAsync()
    {
        if (string.IsNullOrWhiteSpace(Organization) || string.IsNullOrWhiteSpace(Pat))
        {
            AdoStatus.Set(ConnectionState.NotConfigured, "Organization and PAT are required");
            return Task.CompletedTask;
        }

        return RunConnectionTestAsync(AdoStatus, async () =>
        {
            using var client = new AdoApiClient(Organization.Trim(), Project.Trim(), Pat.Trim());
            var userId = await client.GetMyProfileIdAsync();
            return string.IsNullOrEmpty(userId)
                ? (ConnectionState.AuthFailed, "Auth failed, check your PAT")
                : (ConnectionState.Connected, $"Connected as {userId[..Math.Min(8, userId.Length)]}…");
        }, SaveAdoConnection);
    }

    [RelayCommand]
    private async Task LoadSentryProjectsAsync()
    {
        if (!_settings.HasSentryCredentials
            && (string.IsNullOrWhiteSpace(SentryOrganization) || string.IsNullOrWhiteSpace(SentryToken)))
        {
            SentryProjectPickerStatus = "Enter the organization and token first";
            return;
        }

        IsLoadingSentryProjects = true;
        SentryProjectPickerStatus = "Loading projects…";
        int load = ++_sentryProjectLoad;
        try
        {
            var region = string.IsNullOrWhiteSpace(SentryRegionUrl) ? "https://sentry.io" : SentryRegionUrl.Trim();
            using var client = new SentryApiClient($"{region.TrimEnd('/')}/api/0", SentryToken.Trim());
            var slugs = await client.GetProjectSlugsAsync(SentryOrganization.Trim());
            if (load != _sentryProjectLoad) return;

            var selected = new HashSet<string>(
                AvailableSentryProjects.Where(p => p.IsSelected).Select(p => p.Slug));
            foreach (var slug in _settings.WatchedSentryProjects)
                selected.Add(slug);

            AvailableSentryProjects.Clear();
            foreach (var slug in slugs)
            {
                var project = new SelectableSentryProject
                {
                    Slug = slug,
                    IsSelected = selected.Contains(slug),
                };

                // Ticking a box is an explicit choice and must not need a separate save.
                project.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(SelectableSentryProject.IsSelected))
                        PersistWatchedSentryProjects();
                };

                AvailableSentryProjects.Add(project);
            }

            SentryProjectPickerStatus = $"{slugs.Count} project{(slugs.Count != 1 ? "s" : "")} found";
        }
        catch (Exception ex) when (load == _sentryProjectLoad)
        {
            SentryProjectPickerStatus = ex.Message;
        }
        catch (Exception) { }
        finally
        {
            if (load == _sentryProjectLoad) IsLoadingSentryProjects = false;
        }
    }

    /// <summary>
    /// Rebuilds the per-project sections from the last poll. Separate from the poll handler so a
    /// mute or a dismiss can repaint without re-running everything else.
    /// </summary>
    private void RebuildSentryList()
    {
        foreach (var issue in _lastSentryIssues)
        {
            issue.IsMuted = _settings.IsSentryIssueMuted(issue.Id);
            issue.ApplyRaise(
                _settings.IsSentryIssueFlagged(issue.Id),
                _settings.GetSentryFlagReason(issue.Id));
        }

        // Set aside for being assigned waits with the muted ones, unless it has come back
        // as an alert, which is shown with the alerts instead.
        MutedCrashCount = _lastSentryIssues.Count(i => i.IsMuted || (i.IsSetAside && !i.IsFlagged));
        HasMutedCrashes = MutedCrashCount > 0;
        if (ShowMutedCrashes && MutedCrashCount == 0) ShowMutedCrashes = false;

        IEnumerable<SentryIssueItem> ranked = SentryMonitor.Ranked(_lastSentryIssues, RankCrashesByAllTime);

        Sync(CrashActions, ranked
            .Where(i => ShowMutedCrashes
                ? i.IsMuted || (i.IsSetAside && !i.IsFlagged)
                : i.IsFlagged && !i.IsMuted));

        // An alert is already on screen above, so the top lists hold the rest. Muted issues are
        // shown only where asked for.
        IEnumerable<SentryIssueItem> listed = ShowMutedCrashes
            ? []
            : ranked.Where(i => !i.IsFlagged && !i.IsMuted && !i.IsSetAside);

        bool lens = _lastSentryIssues.Any(i => i.IsReleaseJudged);
        if (lens != _hasReleaseLens)
        {
            _hasReleaseLens = lens;
            OnPropertyChanged(nameof(TopCrashesHeading));
            OnPropertyChanged(nameof(TopReportsHeading));
        }

        // Now is the shipped app, so what only older releases have is folded away under it. All
        // time is what a crash has cost, old installs included, so it lists everything.
        bool foldOld = !RankCrashesByAllTime;
        Sync(TopCrashes, listed.Where(i => i.IsCrash && !(foldOld && i.IsOldInstallsOnly)).Take(TopCrashCount));
        Sync(OlderReleaseCrashes, foldOld ? listed.Where(i => i.IsCrash && i.IsOldInstallsOnly) : []);
        OnPropertyChanged(nameof(OlderReleaseCrashesHeading));
        Sync(TopReports, listed.Where(i => !i.IsCrash).Take(TopReportCount));

        RebuildReleaseTiles();

        Summarise(CrashSummaries, _lastSentryIssues
            .GroupBy(i => i.ProjectSlug)
            .OrderBy(g => g.Key)
            .Select(g => (g.Key, SentryProjectUrl(g.Key),
                          g.Count(), g.Count(i => i.IsFlagged), g.Count(i => i.IsMuted),
                          $"{g.Count()} unresolved")));

        // Every rebuild, not only a poll's: a mute or a dismiss changes what the pane line and
        // the sliver say as much as new data does.
        RefreshPaneStatuses();
    }

    private string SentryProjectUrl(string slug)
    {
        var region = string.IsNullOrWhiteSpace(_settings.SentryRegionUrl)
            ? "https://sentry.io"
            : _settings.SentryRegionUrl.TrimEnd('/');
        var org = Uri.EscapeDataString(_settings.SentryOrganization);
        return $"{region}/organizations/{org}/issues/?query={Uri.EscapeDataString("is:unresolved")}"
             + $"&project={Uri.EscapeDataString(slug)}";
    }

    /// <summary>
    /// Replaces a list in place. Clearing and refilling leaves the scroll viewer holding an
    /// offset into content that no longer exists, which shows up as a half-drawn first row.
    /// </summary>
    private static void Sync<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        var wanted = source.ToList();

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(target[i])) target.RemoveAt(i);
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            var existing = target.IndexOf(wanted[i]);
            if (existing < 0) target.Insert(i, wanted[i]);
            else if (existing != i) target.Move(existing, i);
        }
    }

    /// <summary>
    /// Updates the summary rows in place, so a row does not flicker or lose its position each
    /// time a poll lands.
    /// </summary>
    private static void Summarise(
        ObservableCollection<SourceSummary> rows,
        IEnumerable<(string Name, string Url, int Total, int Flagged, int Muted, string Breakdown)> source)
    {
        var seen = new HashSet<string>();

        foreach (var (name, url, total, flagged, muted, breakdown) in source)
        {
            seen.Add(name);
            var row = rows.FirstOrDefault(r => r.Name == name);
            if (row is null)
            {
                row = new SourceSummary { Name = name, Url = url };
                rows.Add(row);
            }

            row.Total = total;
            row.Flagged = flagged;
            row.Muted = muted;
            row.Breakdown = breakdown;
        }

        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(rows[i].Name)) rows.RemoveAt(i);
        }
    }

    /// <summary>Portal link for a watched resource, empty when its ARM id was never stored.</summary>
    private string PortalResourceUrl(string resourceName)
    {
        // A resource watched for some roles only is named with them, after the resource itself.
        string name = resourceName.Split(" › ")[0];
        var entry = _settings.WatchedAppInsights.Values
            .FirstOrDefault(v => AppSettings.NameOf(v) == name);

        var id = entry is null ? "" : AppSettings.ResourceIdOf(entry);
        return id.Length == 0 ? "" : $"https://portal.azure.com/#resource{id}/overview";
    }

    /// <summary>Names the kinds of trouble on a resource, loudest first.</summary>
    private static string DescribeKinds(IEnumerable<ServiceFinding> findings)
    {
        var parts = findings
            .GroupBy(f => f.Kind)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Count()} {Describe(g.Key)}")
            .ToList();

        return string.Join(" · ", parts);

        static string Describe(FindingKind kind) => kind switch
        {
            FindingKind.FailureRate => "failing",
            FindingKind.Latency => "slow",
            FindingKind.Dependency => "dependency",
            FindingKind.NoTraffic => "silent",
            FindingKind.Exception => "throwing",
            _ => "other",
        };
    }

    [RelayCommand]
    private void OpenSummary(SourceSummary? summary)
    {
        if (summary is null || !summary.HasUrl) return;

        // Report a launch failure against whichever connection the row belongs to.
        var status = summary.Url.Contains("portal.azure.com", StringComparison.OrdinalIgnoreCase)
            ? AppInsightsStatus
            : SentryStatus;

        OpenUrl(summary.Url, status);
    }

    [RelayCommand]
    private void OpenServiceFinding(ServiceFinding? finding)
    {
        if (finding is null || !finding.HasPortalUrl) return;

        // The portal lands on its own furniture rather than on the query, so say what to expect
        // once rather than let the view look empty.
        if (ExplainPortalView)
        {
            _pendingPortalFinding = finding;
            PortalHintSubject = finding.Subject;
            PortalHintDismissed = false;
            IsPortalHintVisible = true;
            return;
        }

        OpenUrl(finding.PortalUrl, AppInsightsStatus);
    }

    /// <summary>Opens the server tile's worst failure, the way opening its card would.</summary>
    [RelayCommand]
    private void OpenServerTile()
    {
        if (ServerTile?.Worst is { } worst) OpenServiceFinding(worst);
    }

    /// <summary>The strip shows while either source it judges is on.</summary>
    public bool IsNowStripVisible => SentryEnabled || AppInsightsEnabled;

    /// <summary>Opens the finding the explainer is holding, honoring its "do not show again".</summary>
    [RelayCommand]
    private void ConfirmPortalHint()
    {
        var finding = _pendingPortalFinding;
        IsPortalHintVisible = false;
        _pendingPortalFinding = null;

        if (PortalHintDismissed)
        {
            ExplainPortalView = false;
            _settings.ExplainPortalView = false;
            _settings.Save();
        }

        if (finding is not null) OpenUrl(finding.PortalUrl, AppInsightsStatus);
    }

    /// <summary>Closes the explainer without opening anything, and without changing the setting.</summary>
    [RelayCommand]
    private void CancelPortalHint()
    {
        IsPortalHintVisible = false;
        _pendingPortalFinding = null;
    }

    [RelayCommand]
    private void ToggleSentryIssueMuted(SentryIssueItem? issue)
    {
        if (issue is null) return;

        if (issue.IsMuted)
        {
            _settings.UnmuteSentryIssue(issue.Id);
            issue.IsMuted = false;
            issue.MutedAtUserCount = 0;
        }
        else
        {
            // Muting is a stronger answer than dismissing, so it settles the alert too.
            _settings.MuteSentryIssue(issue.Id, issue.RecentUserCount, issue.RecentEventCount);
            _settings.DismissSentryIssue(issue.Id);
            issue.IsMuted = true;
            issue.IsFlagged = false;
            issue.FlagReason = "";
            issue.MutedAtUserCount = issue.RecentUserCount;
        }

        RebuildSentryList();
    }

    /// <summary>
    /// Clears a raised alert, which is what lets the issue fall back into plain impact order.
    /// </summary>
    /// <summary>Rebuilds the per-resource sections from the last Application Insights poll.</summary>
    /// <summary>
    /// One line per pane saying whether it is clear, stale or broken, and when it last looked.
    /// Without it an empty pane cannot be told apart from one that never ran.
    /// </summary>
    private static string PaneLine(ConnectionStatus status, DateTimeOffset? last, bool anything)
    {
        var checkedAt = last is null ? "never checked" : "checked " + last.Value.ToString("HH:mm");

        if (status.State == ConnectionState.Connecting) return "checking…";
        if (status.NeedsAttention) return $"{status.Glyph} {status.StateText}  ·  {checkedAt}";

        // A pane that has not looked yet is not a pane with nothing to report. The first poll can
        // take a while, and "all clear" during it is a claim Huginn has no basis for.
        if (last is null) return checkedAt;

        return anything ? checkedAt : $"all clear  ·  {checkedAt}";
    }

    /// <summary>
    /// What an empty pane says. A source that cannot report must never be described as quiet:
    /// "nothing is wrong" and "I cannot tell" look identical otherwise, and only one is good news.
    /// </summary>
    private static string EmptyPaneText(ConnectionStatus status, DateTimeOffset? last, string quiet) =>
        status.NeedsAttention
            ? $"Not reporting: {status.StateText}. Empty because Huginn cannot see, not because "
              + "there is nothing to see."
            : last is null
                ? "Not checked yet. Nothing is known about this until the first check finishes."
                : quiet;

    public string CrashEmptyText => EmptyPaneText(
        SentryStatus, _sentryLastPolled, "None right now.");

    public string ServiceEmptyText => EmptyPaneText(
        AppInsightsStatus, _serviceLastPolled,
        "Nothing raised. Failing routes, slow routes and dead resources appear here.");

    /// <summary>
    /// Whether the services pane knows anything yet. Until it does, the reason is said once at the
    /// top rather than every section claiming to have nothing in it.
    /// </summary>
    public bool IsServiceStateUnknown => AppInsightsStatus.NeedsAttention || _serviceLastPolled is null;

    /// <summary>What an empty section says, which depends on whether anything is known at all.</summary>
    public string ServiceSectionEmptyText =>
        IsServiceStateUnknown ? "Not known yet."
        : ShowMutedServices ? "None muted."
        : "None right now.";

    private void RefreshPaneStatuses()
    {
        OnPropertyChanged(nameof(CrashEmptyText));
        OnPropertyChanged(nameof(ServiceEmptyText));
        OnPropertyChanged(nameof(IsServiceStateUnknown));
        OnPropertyChanged(nameof(ServiceSectionEmptyText));

        AdoPaneStatus = PaneLine(AdoStatus, _adoLastPolled, true);
        SentryPaneStatus = PaneLine(SentryStatus, _sentryLastPolled, CrashActions.Count > 0);
        ServicePaneStatus = PaneLine(AppInsightsStatus, _serviceLastPolled, ServiceActions.Count > 0);

        AdoSliverCount = SliverCount(AdoAttentionCount());
        SentrySliverCount = SliverCount(CrashActions.Count);
        ServicesSliverCount = SliverCount(ServiceActions.Count);

        ExportForAgents();
    }

    /// <summary>
    /// Publishes what the dashboard is showing, for readers that are not looking at it. Written
    /// on the same beat as the pane statuses, so it is never staler than the window.
    /// </summary>
    private void ExportForAgents()
    {
        AgentSource Source(ConnectionStatus status, DateTimeOffset? polled) => new()
        {
            Name = status.Title,
            State = status.IsEnabled ? status.State.ToString() : "Off",
            Message = status.IsEnabled ? status.Message : "Turned off in Huginn's settings",
            LastPolled = polled == default ? null : polled,
            NeedsAttention = status.NeedsAttention,
        };

        SnapshotStore.Write(SnapshotBuilder.Build(
            [
                Source(AdoStatus, _adoLastPolled),
                Source(SentryStatus, _sentryLastPolled),
                Source(AppInsightsStatus, _serviceLastPolled),
            ],
            [
                new("ready-to-complete", ReadyToMergePrs),
                new("failed-validation", FailedValidationPrs),
                new("missing-reviewers", UnstaffedPrs),
                new("autocomplete-off", AutoCompleteOffPrs),
                new("awaiting-review", ReadyToReviewPrs),
                new("mine", MyActivePrs),
                new("acknowledged", AcknowledgedPrs),
            ],
            [
                new("failed", FailedBuilds),
                new("retrying", RetryingBuilds),
                new("acknowledged", AcknowledgedBuilds),
            ],
            _lastSentryIssues,
            _lastFindings,
            _lastSuppressed,
            UnreadableResources,
            _settings.GetWebBaseUrl(),
            _poller?.SentryCurrentReleases ?? [],
            _poller?.SentryCurrentReleaseHealth,
            ReleaseTiles.Count == 0 && ServerTile is null
                ? null
                : SnapshotBuilder.Health(ReleaseTiles, ServerTile, OverallLevel, OverallDetail),
            ActiveUsers));
    }

    /// <summary>
    /// Settles which findings have stopped failing against the deploy known now. The poll that
    /// produced them may have run before the deploy was read, and the next is a poll interval away.
    /// </summary>
    /// <returns>Whether any finding changed.</returns>
    private bool RejudgeStopped()
    {
        Deploy? deploy = _poller?.LatestDeploy;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool changed = false;
        foreach (ServiceFinding finding in _lastFindings)
        {
            string reason = FindingStaleness.Reason(finding, deploy, now);
            if (reason == finding.StoppedReason) continue;
            finding.StoppedReason = reason;
            finding.IsStopped = reason.Length > 0;
            changed = true;
        }

        return changed;
    }

    private void RebuildServiceGroups()
    {
        RejudgeStopped();
        foreach (var finding in _lastFindings)
        {
            finding.IsMuted = _settings.IsFindingMuted(finding.Id);
            finding.MutedAtMagnitude = _settings.GetFindingMutedAt(finding.Id);
        }

        MutedServiceCount = _lastFindings.Count(f => f.IsMuted);
        HasMutedServices = MutedServiceCount > 0;
        if (ShowMutedServices && MutedServiceCount == 0) ShowMutedServices = false;

        Sync(ServiceActions, _lastFindings.Where(f => f.IsMuted == ShowMutedServices && (ShowMutedServices || !f.IsStopped)));
        Sync(StoppedFindings, ShowMutedServices ? [] : _lastFindings.Where(f => !f.IsMuted && f.IsStopped));
        OnPropertyChanged(nameof(StoppedFindingsHeading));

        foreach (ServiceSection section in ServiceSections)
            Sync(section.Findings, ServiceActions.Where(f => f.Kind == section.Kind));

        OnPropertyChanged(nameof(ServiceSectionEmptyText));

        Summarise(ServiceSummaries, _lastFindings
            .GroupBy(f => f.ResourceName)
            .OrderBy(g => g.Key)
            .Select(g => (g.Key, PortalResourceUrl(g.Key),
                          g.Count(), 0, g.Count(f => f.IsMuted), DescribeKinds(g))));

        // As for crashes: a mute, a dismiss or an ignore rule changes what the pane says.
        RebuildReleaseTiles();
        RefreshPaneStatuses();
    }

    partial void OnSelectedWindowChanged(WindowChoice? value)
    {
        if (value is null || _settings.AppInsightsWindowMinutes == value.Minutes) return;
        _settings.AppInsightsWindowMinutes = value.Minutes;
        _settings.Save();

        // The pane says which window it shows, so a change is measured straight away rather than
        // leaving the old window's findings under the new name until the next scheduled check.
        _ = RefreshAsync(force: true);
    }

    partial void OnShowMutedCrashesChanged(bool value) => RebuildSentryList();

    partial void OnRankCrashesByAllTimeChanged(bool value)
    {
        if (_settings.RankSentryByAllTime != value)
        {
            _settings.RankSentryByAllTime = value;
            _settings.Save();
        }

        RebuildSentryList();
    }

    /// <summary>Crashes listed under the alerts. Enough to choose work from, few enough to read.</summary>
    private const int TopCrashCount = 10;

    /// <summary>Warning and info issues listed. Fewer, since none of them is a crash.</summary>
    private const int TopReportCount = 5;

    partial void OnShowMutedServicesChanged(bool value) => RebuildServiceGroups();

    [RelayCommand]
    private void ToggleServiceFindingMuted(ServiceFinding? finding)
    {
        if (finding is null) return;

        if (finding.IsMuted)
        {
            _settings.UnmuteFinding(finding.Id);
            finding.IsMuted = false;
        }
        else
        {
            // Muting settles the alert too, as it does for Sentry.
            _settings.MuteFinding(finding.Id, finding.Magnitude);
            _settings.DismissFinding(finding.Id);
            finding.IsMuted = true;
            finding.IsFlagged = false;
            finding.FlagReason = "";
        }

        RebuildServiceGroups();
    }

    /// <summary>What the user is typing into the add-a-pattern box.</summary>
    [ObservableProperty]
    private string _newIgnorePattern = "";

    private void RefreshIgnoredPatterns() => Sync(IgnoredPatterns, _settings.IgnoredSubjects);

    /// <summary>
    /// Promotes something out of the held-back list. This is the action that makes the list worth
    /// showing: seeing a route of yours in there is only useful if you can do something about it.
    /// </summary>
    [RelayCommand]
    private void AlwaysShow(IgnoredSubject? entry)
    {
        if (entry == null || _settings.AlwaysShownSubjects.Contains(entry.Subject)) return;

        _settings.AlwaysShownSubjects.Add(entry.Subject);

        // A promoted subject must not still be matched by a pattern, or nothing would change.
        _settings.IgnoredSubjects.RemoveAll(p => Glob.Matches(p, entry.Subject));
        _settings.Save();

        RefreshIgnoredPatterns();
        RefreshAlwaysShown();
        SuppressedSummary = $"\"{entry.Subject}\" will be reported from the next check.";
    }

    /// <summary>Turns a held-back entry into a rule of its own, so it stays gone.</summary>
    [RelayCommand]
    private void NeverShow(IgnoredSubject? entry)
    {
        if (entry == null || _settings.IgnoredSubjects.Contains(entry.Subject)) return;

        _settings.IgnoredSubjects.Add(entry.Subject);
        _settings.AlwaysShownSubjects.Remove(entry.Subject);
        _settings.Save();

        RefreshIgnoredPatterns();
        RefreshAlwaysShown();
    }

    [RelayCommand]
    private void StopAlwaysShowing(string? subject)
    {
        if (subject == null || !_settings.AlwaysShownSubjects.Remove(subject)) return;

        _settings.Save();
        RefreshAlwaysShown();
    }

    private void RefreshAlwaysShown() => Sync(AlwaysShownSubjects, _settings.AlwaysShownSubjects);

    [RelayCommand]
    private void AddIgnorePattern()
    {
        string pattern = NewIgnorePattern.Trim();
        if (pattern.Length == 0 || _settings.IgnoredSubjects.Contains(pattern)) return;

        _settings.IgnoredSubjects.Add(pattern);
        _settings.Save();
        NewIgnorePattern = "";

        RefreshIgnoredPatterns();
        RefreshAlwaysShown();
        _lastFindings.RemoveAll(f => Glob.Matches(pattern, f.Subject));
        RebuildServiceGroups();
    }

    [RelayCommand]
    private void RemoveIgnorePattern(string? pattern)
    {
        if (pattern == null || !_settings.IgnoredSubjects.Remove(pattern)) return;

        _settings.Save();
        RefreshIgnoredPatterns();

        // What it was hiding only comes back on the next poll, so say so rather than
        // leaving the list looking unchanged.
        SuppressedSummary = $"Removed \"{pattern}\". Anything it was hiding returns on the next check.";
    }

    /// <summary>
    /// Stops a subject ever becoming a finding again. Broader than muting, which is for something
    /// of yours that you have accepted: this is for traffic that is not yours at all.
    /// </summary>
    [RelayCommand]
    private void IgnoreServiceFinding(ServiceFinding? finding)
    {
        if (finding == null) return;
        if (_settings.IgnoredSubjects.Contains(finding.Subject)) return;

        _settings.IgnoredSubjects.Add(finding.Subject);
        _settings.Save();
        RefreshIgnoredPatterns();

        // Drop it now rather than leaving it on screen until the next poll.
        _lastFindings.RemoveAll(f => f.Subject == finding.Subject);
        RebuildServiceGroups();
    }

    [RelayCommand]
    private Task CopyFindingQueryAsync(ServiceFinding? finding) =>
        finding == null ? Task.CompletedTask : CopyTextAsync(finding.EvidenceQuery);

    [RelayCommand]
    private void DismissServiceFinding(ServiceFinding? finding)
    {
        if (finding is null) return;
        _settings.DismissFinding(finding.Id);
        finding.IsFlagged = false;
        finding.FlagReason = "";
        RebuildServiceGroups();
    }

    [RelayCommand]
    private void DismissSentryIssue(SentryIssueItem? issue)
    {
        if (issue is null) return;
        _settings.DismissSentryIssue(issue.Id);
        issue.IsFlagged = false;
        issue.FlagReason = "";
        RebuildSentryList();
    }

    private void PersistWatchedSentryProjects()
    {
        _settings.WatchedSentryProjects = AvailableSentryProjects
            .Where(p => p.IsSelected).Select(p => p.Slug).ToList();
        _settings.Save();
        _poller?.InvalidateSentryReleases();

        SentryStatus.Set(
            _settings.IsSentryConfigured ? ConnectionState.Connected : ConnectionState.NotConfigured,
            _settings.IsSentryConfigured
                ? $"Watching {_settings.WatchedSentryProjects.Count} project"
                  + (_settings.WatchedSentryProjects.Count == 1 ? "" : "s")
                : "No projects selected");
    }

    [RelayCommand]
    private void OpenSentryIssue(SentryIssueItem? issue)
    {
        if (issue is null || string.IsNullOrEmpty(issue.Permalink)) return;
        OpenUrl(issue.Permalink, SentryStatus);
    }

    private AzureSignIn CreateAzureSignIn() =>
        new("appinsights", AppInsightsTenantId?.Trim(), AppInsightsClientId?.Trim());

    /// <summary>
    /// Picks up a previous sign-in without prompting, so a restart does not demand the browser.
    /// </summary>
    private async Task ResumeAzureSignInAsync()
    {
        var signIn = CreateAzureSignIn();
        if (!signIn.HasStoredAccount)
        {
            AppInsightsStatus.Set(ConnectionState.NotConfigured);
            return;
        }

        try
        {
            var (credential, account) = await signIn.GetCredentialAsync(allowPrompt: false);

            if (!await signIn.IsStillSignedInAsync(credential))
            {
                AppInsightsAccount = "";
                AppInsightsStatus.Set(ConnectionState.AuthFailed, "Sign-in expired, sign in again");
                return;
            }

            AppInsightsAccount = account;
            ReportAppInsightsState();
        }
        catch (Exception ex)
        {
            AppInsightsAccount = "";
            AppInsightsStatus.Set(ConnectionState.AuthFailed, ex.Message);
        }
    }

    /// <summary>
    /// Sign-in opens the system default browser and then waits for it to redirect back. Closing
    /// that browser strands the wait, so it is bounded and cancellable.
    /// </summary>
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

    private CancellationTokenSource? _azureSignInCts;

    [RelayCommand]
    private async Task SignInToAzureAsync()
    {
        CancelAzureSignIn();
        _azureSignInCts = new CancellationTokenSource(SignInTimeout);
        var ct = _azureSignInCts.Token;

        AppInsightsStatus.Set(ConnectionState.Connecting, "Waiting for your browser… (Cancel to stop)");
        try
        {
            var (_, account) = await CreateAzureSignIn().GetCredentialAsync(allowPrompt: true, ct);
            AppInsightsAccount = account;
            SaveAppInsightsConnection();
            ReportAppInsightsState();
            await LoadComponentsAsync();
        }
        catch (OperationCanceledException)
        {
            AppInsightsStatus.Set(ConnectionState.NotConfigured, "Sign-in cancelled");
        }
        catch (Exception ex)
        {
            AppInsightsStatus.Set(ConnectionState.Error, ex.Message);
        }
        finally
        {
            _azureSignInCts?.Dispose();
            _azureSignInCts = null;
        }
    }

    [RelayCommand]
    private void CancelAzureSignIn()
    {
        try
        {
            _azureSignInCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already finished; nothing to stop.
        }
    }

    /// <summary>
    /// Being signed in and watching nothing is not the same as being signed out, and reporting
    /// them identically reads as having been logged out.
    /// </summary>
    private void ReportAppInsightsState()
    {
        if (string.IsNullOrEmpty(AppInsightsAccount))
        {
            AppInsightsStatus.Set(ConnectionState.NotConfigured, "Not signed in");
            return;
        }

        var watched = _settings.WatchedAppInsights.Count;
        AppInsightsStatus.Set(
            watched > 0 ? ConnectionState.Connected : ConnectionState.NotConfigured,
            watched > 0
                ? $"{AppInsightsAccount}, watching {watched} resource{(watched == 1 ? "" : "s")}"
                : $"{AppInsightsAccount}, no resources selected");
    }

    [RelayCommand]
    private void SignOutOfAzure()
    {
        CreateAzureSignIn().SignOut();
        AppInsightsAccount = "";
        _pickerCredential = null;
        AvailableComponents.Clear();
        FilteredComponents.Clear();
        ComponentPickerStatus = "";
        ReportAppInsightsState();
    }

    [RelayCommand]
    private async Task LoadComponentsAsync()
    {
        var signIn = CreateAzureSignIn();
        if (!signIn.HasStoredAccount)
        {
            ComponentPickerStatus = "Sign in first";
            return;
        }

        IsLoadingComponents = true;
        ComponentPickerStatus = "Loading resources…";
        try
        {
            // The user pressed a button, so falling through to the browser when the cached
            // sign-in has lapsed is better than telling them interaction is required. Bounded,
            // because a browser that is closed rather than completed never comes back.
            using var cts = new CancellationTokenSource(SignInTimeout);
            var (credential, account) = await signIn.GetCredentialAsync(allowPrompt: true, cts.Token);
            AppInsightsAccount = account;
            _pickerCredential = credential;
            using var client = new AppInsightsApiClient(credential);
            var found = await client.GetComponentsAsync(cts.Token);

            var selected = new HashSet<string>(
                AvailableComponents.Where(c => c.IsSelected).Select(c => c.AppId));
            foreach (var id in _settings.WatchedAppInsights.Keys)
                selected.Add(id);

            AvailableComponents.Clear();
            foreach (var c in found
                .OrderByDescending(c => selected.Contains(c.AppId))
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                var component = new SelectableComponent
                {
                    AppId = c.AppId,
                    DisplayName = c.Name,
                    ResourceId = c.ResourceId,
                    Qualifier = c.Qualifier,
                    IsSelected = selected.Contains(c.AppId),
                    Roles = _settings.AppInsightsRoles.TryGetValue(c.AppId, out List<string>? roles)
                        ? string.Join(", ", roles)
                        : "",
                };

                component.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName is nameof(SelectableComponent.IsSelected) or nameof(SelectableComponent.Roles))
                        PersistWatchedComponents();
                    if (e.PropertyName is nameof(SelectableComponent.IsSelected) && component.IsSelected
                        && component.SeenRoles.Count == 0)
                        _ = LoadRolesAsync(component);
                };

                AvailableComponents.Add(component);
            }

            foreach (var component in AvailableComponents.Where(c => c.IsSelected))
                _ = LoadRolesAsync(component);

            ComponentPickerStatus = $"{found.Count} resource{(found.Count != 1 ? "s" : "")} visible to you";
            ComponentFilter = "";
            ApplyComponentFilter();
        }
        catch (OperationCanceledException)
        {
            ComponentPickerStatus = "Sign-in cancelled or timed out";
        }
        catch (Exception ex)
        {
            ComponentPickerStatus = ex.Message;
        }
        finally
        {
            IsLoadingComponents = false;
        }
    }

    /// <summary>
    /// The sign-in the resource list was loaded with, kept for looking up each watched resource's
    /// roles while the list is shown.
    /// </summary>
    private Azure.Core.TokenCredential? _pickerCredential;

    /// <summary>Lists the roles reporting to a watched resource, so a shared one can be narrowed by ticking.</summary>
    private async Task LoadRolesAsync(SelectableComponent component)
    {
        if (_pickerCredential is not { } credential) return;

        component.RolesStatus = "Looking up the services reporting here…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            using var client = new AppInsightsApiClient(credential);
            var roles = CloudRoles.From(await client.QueryAsync(component.AppId, CloudRoles.Query, cts.Token));
            component.ShowSeenRoles(roles);
            component.RolesStatus = roles.Count == 0
                ? "No service reported here in the last day."
                : "Tick the services to judge. With none ticked, the whole resource is judged.";
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not list the roles of {component.DisplayName}: {ex.Message}");
            component.RolesStatus = $"Could not list the services reporting here: {ex.Message}";
        }
    }

    private void PersistWatchedComponents()
    {
        _settings.WatchedAppInsights = AvailableComponents
            .Where(c => c.IsSelected)
            .ToDictionary(c => c.AppId, c => c.ResourceId.Length > 0 ? c.ResourceId : c.DisplayName);

        _settings.AppInsightsRoles = AvailableComponents
            .Where(c => c.IsSelected && c.RoleList.Count > 0)
            .ToDictionary(c => c.AppId, c => c.RoleList);
        _settings.Save();
        _poller?.InvalidateActiveUsers();
        ReportAppInsightsState();
    }

    private void ApplyComponentFilter()
    {
        FilteredComponents.Clear();
        var filter = ComponentFilter?.Trim() ?? "";
        foreach (var c in AvailableComponents)
        {
            if (filter.Length == 0
                || c.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || c.Qualifier.Contains(filter, StringComparison.OrdinalIgnoreCase))
                FilteredComponents.Add(c);
        }
    }

    private Task TestAppInsightsAsync()
    {
        var signIn = CreateAzureSignIn();
        if (!signIn.HasStoredAccount)
        {
            AppInsightsStatus.Set(ConnectionState.NotConfigured, "Sign in first");
            return Task.CompletedTask;
        }

        var watched = AvailableComponents.Where(c => c.IsSelected).Select(c => c.AppId).ToList();
        if (watched.Count == 0) watched = [.. _settings.WatchedAppInsights.Keys];
        if (watched.Count == 0)
        {
            AppInsightsStatus.Set(ConnectionState.NotConfigured, "Pick at least one resource to watch");
            return Task.CompletedTask;
        }

        return RunConnectionTestAsync(AppInsightsStatus, async () =>
        {
            var (credential, account) = await signIn.GetCredentialAsync(allowPrompt: true);
            using var client = new AppInsightsApiClient(credential);

            // Cheapest query that proves both the token and the resource are usable.
            var table = await client.QueryAsync(watched[0], "requests | limit 1 | project timestamp");
            return (ConnectionState.Connected,
                $"Signed in as {account}, {watched.Count} resource{(watched.Count != 1 ? "s" : "")} readable"
                + (table.Rows.Count == 0 ? " (no recent requests)" : ""));
        }, SaveAppInsightsConnection);
    }

    private Task TestSentryAsync()
    {
        if (string.IsNullOrWhiteSpace(SentryOrganization) || string.IsNullOrWhiteSpace(SentryToken))
        {
            SentryStatus.Set(ConnectionState.NotConfigured, "Organization and token are required");
            return Task.CompletedTask;
        }

        return RunConnectionTestAsync(SentryStatus, async () =>
        {
            var region = string.IsNullOrWhiteSpace(SentryRegionUrl) ? "https://sentry.io" : SentryRegionUrl.Trim();
            using var client = new SentryApiClient($"{region.TrimEnd('/')}/api/0", SentryToken.Trim());
            var name = await client.GetOrganizationNameAsync(SentryOrganization.Trim());
            return string.IsNullOrEmpty(name)
                ? (ConnectionState.AuthFailed, "Auth failed, check the token and its scopes")
                : (ConnectionState.Connected, $"Connected to {name}");
        }, SaveSentryConnection);
    }

    /// <summary>
    /// Minimum time the Testing state stays on screen. These calls can finish faster than the eye
    /// registers, and an instant result on an already-connected source looks like a dead button.
    /// </summary>
    private static readonly TimeSpan MinimumTestFeedback = TimeSpan.FromMilliseconds(450);

    private static async Task RunConnectionTestAsync(
        ConnectionStatus status,
        Func<Task<(ConnectionState State, string Message)>> probe,
        Action? persist = null)
    {
        status.Set(ConnectionState.Connecting, "Testing…");
        var started = Stopwatch.StartNew();

        (ConnectionState State, string Message) result;
        try
        {
            result = await probe();
        }
        catch (Exception ex)
        {
            result = (ConnectionState.Error, ex.Message);
        }

        // Persist whatever was typed regardless of the outcome. A failing test is usually a
        // wrong region or scope rather than a wrong secret, and discarding the secret because the
        // test failed loses something the user often cannot get again.
        persist?.Invoke();
        var suffix = persist is null ? "" : ", saved";

        var remaining = MinimumTestFeedback - started.Elapsed;
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining);

        status.Set(result.State, result.Message + suffix);
    }

    private void SaveAdoConnection()
    {
        _settings.Organization = Organization.Trim();
        _settings.Project = Project.Trim();
        if (!string.IsNullOrWhiteSpace(Pat)) _settings.SetPat(Pat.Trim());
        _settings.Save();
    }

    private void SaveSentryConnection()
    {
        _settings.SentryOrganization = SentryOrganization.Trim();
        _settings.SentryRegionUrl = SentryRegionUrl.Trim();
        _settings.SentryReleasedBranch = SentryReleasedBranch.Trim();
        _settings.SentryReleaseCutDay = Enum.TryParse(SelectedCutDay, out DayOfWeek cut) ? cut : null;
        if (_settings.SentryEnvironment != SentryEnvironment.Trim())
        {
            _settings.SentryEnvironment = SentryEnvironment.Trim();
            _poller?.InvalidateSentryReleases();
        }
        if (!string.IsNullOrWhiteSpace(SentryToken)) _settings.SetSentryToken(SentryToken.Trim());
        _settings.Save();
    }

    private void SaveAppInsightsConnection()
    {
        _settings.AppInsightsTenantId = AppInsightsTenantId.Trim();
        _settings.AppInsightsClientId = AppInsightsClientId.Trim();
        _settings.DeployRepository = DeployRepository.Trim();
        if (_settings.ActiveUsersMetric != ActiveUsersMetric.Trim())
        {
            _settings.ActiveUsersMetric = ActiveUsersMetric.Trim();
            _poller?.InvalidateActiveUsers();
        }
        _settings.DeployTagPrefixes = [.. DeployTagPrefixesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        _settings.CallerGaveUpCodes =
        [
            .. CallerGaveUpCodesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(c => int.TryParse(c, out int code) ? code : (int?)null)
                .OfType<int>(),
        ];
        if (SelectedWindow is not null) _settings.AppInsightsWindowMinutes = SelectedWindow.Minutes;
        _settings.Save();
    }

    /// <summary>
    /// Lists the project's branch policy types to tick. Those ticked, and any chosen earlier that
    /// the project no longer lists, stay ticked: a list that failed to load must not untick them.
    /// </summary>
    private async Task LoadReadyPoliciesAsync()
    {
        if (string.IsNullOrWhiteSpace(Organization) || string.IsNullOrWhiteSpace(Project)
            || string.IsNullOrWhiteSpace(Pat))
        {
            ReadyPolicyStatus = "Fill in Organization, Project and PAT to list the branch policies.";
            return;
        }

        ReadyPolicyStatus = "Loading branch policies…";
        int load = ++_readyPolicyLoad;
        try
        {
            using var client = new AdoApiClient(Organization.Trim(), Project.Trim(), Pat.Trim());
            List<string> types = await client.GetBranchPolicyTypesAsync();
            if (load != _readyPolicyLoad) return;
            ShowReadyPolicies([.. ReadyPolicyChoices.Where(p => p.IsSelected).Select(p => p.Name)], types);
            ReadyPolicyStatus = types.Count > 0 ? "" : "No branch policies could be read from the project.";
        }
        catch (Exception ex) when (load == _readyPolicyLoad)
        {
            ReadyPolicyStatus = $"Branch policies could not be read: {ex.Message}";
        }
        catch (Exception) { }
    }

    private void ShowReadyPolicies(IReadOnlyCollection<string> selected, IReadOnlyCollection<string> offered)
    {
        ReadyPolicyChoices.Clear();
        foreach (string name in offered.Concat(selected).Distinct(StringComparer.OrdinalIgnoreCase)
                     .Order(StringComparer.OrdinalIgnoreCase))
        {
            ReadyPolicyChoices.Add(new SelectablePolicy
            {
                Name = name,
                IsSelected = selected.Contains(name, StringComparer.OrdinalIgnoreCase),
            });
        }
    }

    /// <summary>
    /// Counts the pipeline, Sentry project and branch policy loads, so one that a newer load has
    /// replaced, such as one for the project before an import, never fills the picker.
    /// </summary>
    private int _pipelineLoad;
    private int _sentryProjectLoad;
    private int _readyPolicyLoad;

    [RelayCommand]
    private async Task LoadPipelinesAsync()
    {
        if (string.IsNullOrWhiteSpace(Organization) || string.IsNullOrWhiteSpace(Project)
            || string.IsNullOrWhiteSpace(Pat))
        {
            PipelinePickerStatus = "⚠";
            PipelinePickerTooltip = "Fill in Organization, Project, and PAT first";
            return;
        }

        IsLoadingPipelines = true;
        PipelinePickerStatus = "Loading pipelines…";
        PipelinePickerTooltip = "";
        int load = ++_pipelineLoad;

        try
        {
            using var client = new AdoApiClient(Organization.Trim(), Project.Trim(), Pat.Trim());
            var definitions = await client.GetBuildDefinitionsAsync();
            if (load != _pipelineLoad) return;

            // Preserve current selections across refresh
            var selected = new HashSet<int>(
                AvailablePipelines.Where(p => p.IsSelected).Select(p => p.Id));
            // Also include persisted selections for first load
            foreach (var id in _settings.WatchedPipelineIds)
                selected.Add(id);

            AvailablePipelines.Clear();
            foreach (var def in definitions
                .OrderByDescending(d => selected.Contains(d.Id))
                .ThenBy(d => d.DisplayName))
            {
                AvailablePipelines.Add(new SelectablePipeline
                {
                    Id = def.Id,
                    DisplayName = def.DisplayName,
                    IsSelected = selected.Contains(def.Id),
                });
            }

            PipelinePickerStatus = $"{definitions.Count} pipeline{(definitions.Count != 1 ? "s" : "")} found";
            PipelinePickerTooltip = "";
            PipelineFilter = "";
            ApplyPipelineFilter();
        }
        catch (Exception ex) when (load == _pipelineLoad)
        {
            PipelinePickerStatus = "⚠";
            PipelinePickerTooltip = ex.Message;
        }
        catch (Exception) { }
        finally
        {
            if (load == _pipelineLoad) IsLoadingPipelines = false;
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => RefreshAsync(force: true);

    /// <summary>
    /// Refresh on regaining focus, which must not re-query the expensive sources just because
    /// the user alt-tabbed back.
    /// </summary>
    public Task RefreshOnFocusAsync() => RefreshAsync(force: false);

    private async Task RefreshAsync(bool force)
    {
        if (_poller == null || !IsConnected) return;
        IsRefreshing = true;
        try
        {
            await _poller.PollNowAsync(force);
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    [RelayCommand]
    private void OpenInBrowser(PullRequestItem? pr)
    {
        if (pr == null) return;
        var url = pr.DevOpsUrl(_settings.GetWebBaseUrl());
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Ignore browser launch failures
        }
    }

    /// <summary>Where this Huginn is, which is what any MCP client has to be pointed at.</summary>
    public string AgentExecutablePath => ClaudeCodeRegistration.ExecutablePath;

    /// <summary>The Claude Code one-liner, for anyone who would rather run it themselves.</summary>
    public string AgentCliCommand => ClaudeCodeRegistration.CliCommand(_settings.EnsureAgentToken());

    /// <summary>Where Claude Code reaches this copy.</summary>
    public string AgentEndpointUrl => McpEndpoint.Url;

    /// <summary>The same server as configuration, for a client that is not Claude Code.</summary>
    public string AgentConfigJson => ClaudeCodeRegistration.ConfigJson;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AgentRegisterLabel))]
    [NotifyPropertyChangedFor(nameof(AgentNeedsPointing))]
    private bool _agentRegistered;

    /// <summary>The registration names this copy, so there is nothing left to do.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AgentRegisterLabel))]
    [NotifyPropertyChangedFor(nameof(AgentNeedsPointing))]
    private bool _agentPointsHere;

    /// <summary>Offered whenever pressing it would change something.</summary>
    public bool AgentNeedsPointing => !AgentPointsHere;

    /// <summary>
    /// Registering and re-pointing are the same action, so the label says which one it is about
    /// to be rather than leaving the reader to work out what pressing it would do.
    /// </summary>
    public string AgentRegisterLabel =>
        AgentRegistered ? "Point at this copy" : "Register with Claude Code";

    [ObservableProperty]
    private bool _claudeCodeFound;

    [ObservableProperty]
    private bool _agentBusy;

    [ObservableProperty]
    private string _agentRegistrationStatus = "";

    /// <summary>The entry last read, so replacing it can put it back if the new one is refused.</summary>
    private ClaudeCodeRegistration.Registration _agentRegistration;


    /// <summary>The endpoint came up after a retry, so the Agents page no longer says it is down.</summary>
    private void OnAgentEndpointChanged() =>
        Dispatcher.UIThread.Post(() => _ = RefreshAgentRegistrationAsync());

    /// <summary>
    /// Reads the current state rather than assuming it. Someone may have registered or removed it
    /// outside Huginn, and a button that lies about what it will do is worse than no button.
    /// </summary>
    private async Task RefreshAgentRegistrationAsync()
    {
        ClaudeCodeFound = ClaudeCodeRegistration.FindClaude() != null;

        AgentRegistrationStatus = ClaudeCodeFound
            ? "Checking…"
            : "Claude Code was not found on this machine. The details below work for any MCP client.";

        if (!ClaudeCodeFound) return;

        if (App.AgentEndpointError is { } error)
        {
            AgentRegistrationStatus = error;
            return;
        }

        var registration = await ClaudeCodeRegistration.ReadRegistrationAsync();

        // An entry that has Claude Code start this very copy over stdio is Huginn's own, made
        // before it served HTTP. An update stops that copy for good, so it is moved over to this
        // copy's address without asking. Any other entry was someone's choice and is left alone.
        string? upgradeFailure = null;
        if (registration.StartsCopyAt(Environment.ProcessPath))
        {
            (bool ok, string message) = await ClaudeCodeRegistration.RegisterAsync(_settings.EnsureAgentToken(), registration);
            if (ok)
            {
                Log.Info($"Replaced the Claude Code entry that started this copy over stdio with {McpEndpoint.Url}");
                registration = await ClaudeCodeRegistration.ReadRegistrationAsync();
            }
            else
            {
                upgradeFailure = message;
                Log.Error($"Could not move the Claude Code entry over to {McpEndpoint.Url}: {message}");
            }
        }

        _agentRegistration = registration;
        AgentRegistered = registration.Registered;
        AgentPointsHere = registration.PointsHere;

        AgentRegistrationStatus = registration switch
        {
            { Registered: false } => "Not registered yet.",
            { PointsHere: true } => $"Registered, reaching this copy at {McpEndpoint.Url}.",
            _ when upgradeFailure != null =>
                $"Claude Code still starts its own copy of Huginn, which an update stops. Moving it over to this copy failed: {upgradeFailure}",
            { IsStdio: true } r => $"Registered, but Claude Code starts another copy of Huginn: {r.Target}",
            { Target.Length: > 0 } r when !string.Equals(r.Target, McpEndpoint.Url, StringComparison.OrdinalIgnoreCase) =>
                $"Registered, but pointing at another address: {r.Target}",
            { Target.Length: > 0 } =>
                "Registered here, but Claude Code could not connect. Pointing it at this copy again renews the token.",
            _ => "Registered. Claude Code did not say where it points.",
        };
    }

    /// <summary>Points Claude Code at this copy, whatever it pointed at before.</summary>
    [RelayCommand]
    private async Task RegisterAgentAsync()
    {
        if (AgentBusy) return;
        AgentBusy = true;
        try
        {
            (bool ok, string message) = await ClaudeCodeRegistration.RegisterAsync(_settings.EnsureAgentToken(), _agentRegistration);
            AgentRegistrationStatus = message;
            if (!ok) return;

            AgentRegistered = true;
            AgentPointsHere = true;
        }
        finally
        {
            AgentBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnregisterAgentAsync()
    {
        if (AgentBusy) return;
        AgentBusy = true;
        try
        {
            (bool ok, string message) = await ClaudeCodeRegistration.UnregisterAsync();
            AgentRegistrationStatus = message;
            if (!ok) return;

            AgentRegistered = false;
            AgentPointsHere = false;
        }
        finally
        {
            AgentBusy = false;
        }
    }

    [RelayCommand]
    private Task CopyAgentCommandAsync() => CopyTextAsync(AgentCliCommand);

    [RelayCommand]
    private Task CopyAgentConfigAsync() => CopyTextAsync(AgentConfigJson);

    private static async Task CopyTextAsync(string text)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow?.Clipboard is { } clipboard)
        {
            try
            {
                var transfer = new DataTransfer();
                transfer.Add(DataTransferItem.CreateText(text));
                await clipboard.SetDataAsync(transfer);
            }
            catch { }
        }
    }

    [RelayCommand]
    private Task CopyPrLinkAsync(PullRequestItem? pr) =>
        pr == null ? Task.CompletedTask : CopyTextAsync(pr.DevOpsUrl(_settings.GetWebBaseUrl()));

    /// <summary>
    /// Copies the reference form rather than the number. A pull request is written !12345 in
    /// Azure DevOps; a bare # there points at a work item instead.
    /// </summary>
    [RelayCommand]
    private Task CopyPrReferenceAsync(PullRequestItem? pr) =>
        pr == null ? Task.CompletedTask : CopyTextAsync($"!{pr.PullRequestId}");

    [RelayCommand]
    private Task CopyPrTitleAsync(PullRequestItem? pr) =>
        CopyIfPresentAsync(pr?.Title);

    [RelayCommand]
    private Task CopyBuildLinkAsync(BuildItem? build) =>
        CopyIfPresentAsync(build?.WebUrl);

    /// <summary>Copies the branch the build ran on, which is usually the next thing to check out.</summary>
    [RelayCommand]
    private Task CopyBuildBranchAsync(BuildItem? build) =>
        CopyIfPresentAsync(build?.BranchShortName);

    [RelayCommand]
    private Task CopyCrashLinkAsync(SentryIssueItem? issue) =>
        CopyIfPresentAsync(issue?.Permalink);

    /// <summary>Copies the short id, which is what a ticket or a chat message wants.</summary>
    [RelayCommand]
    private Task CopyCrashIdAsync(SentryIssueItem? issue) =>
        CopyIfPresentAsync(issue?.ShortId);

    /// <summary>
    /// Copies text unless there is none. An empty clipboard write looks exactly like a
    /// successful one, so nothing is better than quietly replacing what was there.
    /// </summary>
    private static Task CopyIfPresentAsync(string? text) =>
        string.IsNullOrEmpty(text) ? Task.CompletedTask : CopyTextAsync(text);

    [RelayCommand]
    private void OpenBuildInBrowser(BuildItem? build)
    {
        if (build == null || string.IsNullOrEmpty(build.WebUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(build.WebUrl) { UseShellExecute = true });
        }
        catch
        {
            // Ignore browser launch failures
        }
    }

    [RelayCommand]
    private void OpenRetryBuild(BuildItem? build)
    {
        if (build == null || string.IsNullOrEmpty(build.RetryBuildUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(build.RetryBuildUrl) { UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private void ToggleBuildAcknowledged(BuildItem? build)
    {
        if (build == null) return;
        build.IsAcknowledged = !build.IsAcknowledged;
        _settings.SetBuildAcknowledged(build.Id, build.IsAcknowledged);
        if (_lastPollResult != null) HandlePollResult(_lastPollResult);
    }

    [RelayCommand]
    private void TogglePrAcknowledged(PullRequestItem? pr)
    {
        if (pr == null) return;
        pr.IsAcknowledged = !pr.IsAcknowledged;
        _settings.SetPrAcknowledged(pr.PullRequestId, pr.IsAcknowledged);
        if (_lastPollResult != null) HandlePollResult(_lastPollResult);
    }

    [RelayCommand]
    private void OpenPatPage()
    {
        var org = Organization?.Trim();
        if (string.IsNullOrWhiteSpace(org))
        {
            // The URL is organization scoped, so there is nowhere to go until it is filled in.
            AdoStatus.Set(ConnectionState.NotConfigured, "Enter the Organization first");
            return;
        }

        OpenUrl($"https://dev.azure.com/{Uri.EscapeDataString(org)}/_usersSettings/tokens", AdoStatus);
    }

    /// <summary>
    /// Opens a link in the default browser, reporting failure through the connection rather than
    /// leaving a link that silently does nothing.
    /// </summary>
    private static void OpenUrl(string url, ConnectionStatus status)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"Could not open {url}: {ex.Message}");
            status.Set(ConnectionState.Error, $"Could not open the browser: {ex.Message}");
        }
    }

    private void HandlePollResult(PollResult result)
    {
        _lastPollResult = result;
        _adoLastPolled = DateTimeOffset.Now;

        // Apply persisted acknowledgements before categorization so badge math sees them.
        foreach (var pr in result.ReviewPrs.Concat(result.UnstaffedPrs).Concat(result.StaffedMyPrs))
            pr.IsAcknowledged = _settings.IsPrAcknowledged(pr.PullRequestId);
        foreach (var b in result.MyFailedBuilds.Concat(result.WatchedPipelineFailures))
            b.IsAcknowledged = _settings.IsBuildAcknowledged(b.Id);
        ReadyToComplete.Apply(result.ReviewPrs.Concat(result.UnstaffedPrs).Concat(result.StaffedMyPrs),
            _settings.ReadyMayWaitOn);

        var cats = PrCategorizationService.Categorize(result, ShowApproved);

        ReadyToMergePrs.Clear();
        FailedValidationPrs.Clear();
        UnstaffedPrs.Clear();
        AutoCompleteOffPrs.Clear();
        ReadyToReviewPrs.Clear();
        MyActivePrs.Clear();
        FailedBuilds.Clear();
        RetryingBuilds.Clear();
        AcknowledgedPrs.Clear();
        AcknowledgedBuilds.Clear();

        // Acknowledged items get pulled out of their priority sections and shown in a dedicated
        // neutral section at the bottom: preserves visibility but drops the urgency styling.
        AddPrs(cats.ReadyToMerge, ReadyToMergePrs);
        AddPrs(cats.FailedValidation, FailedValidationPrs);
        AddPrs(cats.Unstaffed, UnstaffedPrs);
        AddPrs(cats.AutoCompleteOff, AutoCompleteOffPrs);
        AddPrs(cats.ReadyToReview, ReadyToReviewPrs);
        AddPrs(cats.MyActive, MyActivePrs);

        // Combine my failed builds + watched pipeline failures, one card per pipeline and branch:
        // two branches failing on the same pipeline are two separate problems.
        var allFailed = BuildSupersession.OnePerBranch(
            result.MyFailedBuilds.Concat(result.WatchedPipelineFailures));

        // Split into critical (no retry), de-escalated (retry in progress), or acknowledged
        foreach (var build in allFailed)
        {
            if (build.IsAcknowledged)
                AcknowledgedBuilds.Add(build);
            else if (build.RetryInProgress)
                RetryingBuilds.Add(build);
            else
                FailedBuilds.Add(build);
        }

        HasReadyToMerge = ReadyToMergePrs.Count > 0;
        HasFailedValidation = FailedValidationPrs.Count > 0;
        HasUnstaffedPrs = UnstaffedPrs.Count > 0;
        HasAutoCompleteOffPrs = AutoCompleteOffPrs.Count > 0;
        HasMyActivePrs = MyActivePrs.Count > 0;
        HasReadyToReview = ReadyToReviewPrs.Count > 0;
        HasFailedBuilds = FailedBuilds.Count > 0;
        HasRetryingBuilds = RetryingBuilds.Count > 0;
        HasAcknowledged = AcknowledgedPrs.Count > 0 || AcknowledgedBuilds.Count > 0;
        HiddenApprovedCount = cats.ApprovedByMeCount;

        UpdateBadge();
        RefreshPaneStatuses();
        AnnounceReadyToMerge(cats.ReadyToMerge);

        // Drop acknowledgements for items that have aged out of poll results.
        var alivePrIds = result.ReviewPrs.Concat(result.UnstaffedPrs).Concat(result.StaffedMyPrs)
            .Select(p => p.PullRequestId).ToHashSet();
        var aliveBuildIds = result.MyFailedBuilds.Concat(result.WatchedPipelineFailures)
            .Select(b => b.Id).ToHashSet();
        _settings.PruneAcknowledgements(aliveBuildIds, alivePrIds);
    }

    private void AddPrs(IEnumerable<PullRequestItem> source, ObservableCollection<PullRequestItem> destination)
    {
        foreach (var pr in source)
        {
            if (pr.IsAcknowledged) AcknowledgedPrs.Add(pr);
            else destination.Add(pr);
        }
    }

    private void UpdateBadge() => _badge?.SetBadge(AdoAttentionCount(), OverallLevel);

    /// <summary>The issues on screen carry their release reach and fix states, so releases can be judged on them.</summary>
    private bool _sentryEnriched;

    /// <summary>
    /// Judges each current release against its sessions, its previous release and its crashes,
    /// then settles the strip, the badge, and a toast when the whole turns red.
    /// </summary>
    private void RebuildReleaseTiles()
    {
        if (_poller is null) return;

        // The server line leaves out what has stopped failing, so that is settled first, and the
        // pane rebuilt with it, which comes back here.
        if (RejudgeStopped())
        {
            RebuildServiceGroups();
            return;
        }


        // Unenriched issues have no reach on any release, so judging them would call every
        // release green until enrichment lands. The release lines keep what they showed; the
        // server line is judged regardless.
        List<ReleaseTile> tiles = SentryEnabled && !_sentryEnriched && _sentryLastPolled != default
            ? [.. ReleaseTiles]
            :
        [
            .. (SentryEnabled ? _poller.SentryCurrentReleases : [])
                .Select(r => HealthJudge.Judge(
                    r,
                    _poller.SentryCurrentReleaseHealth.GetValueOrDefault(r.Release),
                    _poller.SentryCurrentReleaseHealthToDate.GetValueOrDefault(r.Release),
                    _poller.SentryPreviousReleaseHealth.GetValueOrDefault(r.Release),
                    _lastSentryIssues,
                    [.. _poller.SentryCurrentReleases.Where(o => o.Release == r.Release && o.Key != r.Key)]))
                .OrderByDescending(t => t.Level)
                .ThenByDescending(t => t.Release.Users),
        ];

        Sync(ReleaseTiles, tiles);

        IReadOnlyList<ActiveUsers> active = _poller.ActiveUsers;
        if (!active.SequenceEqual(ActiveUsers))
        {
            ActiveUsers = active;
            Sync(ActiveUsersRows, active.Where(a => a.HasLine).Select((a, i) => new ActiveUsersRow(a, i)));
        }

        ServerTile = AppInsightsEnabled && _serviceLastPolled != default
            ? ServerJudge.Judge(_poller.LatestDeploy, _lastFindings, DateTimeOffset.UtcNow, _poller.LiveBuilds)
            : null;

        List<(HealthLevel Level, IEnumerable<string> Reasons)> judged =
        [
            .. tiles.Select(t => (t.Level, t.Reasons.Select(why => $"{t.Release.Label}: {why}"))),
            .. ServerTile is null ? [] : new[] { (ServerTile.Level, ServerTile.Reasons.Select(why => $"Server: {why}")) },
        ];

        OverallLevel = HealthJudge.Overall(judged.Select(j => j.Level));
        List<string> reasons = [.. judged.Where(j => j.Level == OverallLevel && j.Level != HealthLevel.Green).SelectMany(j => j.Reasons)];
        OverallDetail = judged.Count == 0
            ? _sentryLastPolled == default ? "Reading the current releases…" : "No current release known"
            : reasons.Count == 0
                ? "Nothing on the current releases or the server needs you"
                : reasons.Count == 1 ? reasons[0] : $"{reasons[0]} (+{reasons.Count - 1} more)";

        // The baseline is the first judgement with every source in, since the sources arrive
        // one at a time and a level from only the first is not what the app was in at launch.
        // A source that failed has reported too: it is not coming, and waiting for it would
        // leave the other one never announcing.
        static bool Reported(bool enabled, DateTimeOffset? polled, ConnectionStatus status) =>
            !enabled || polled is not null || status.State is ConnectionState.AuthFailed or ConnectionState.Error;

        bool everyone = Reported(SentryEnabled, _sentryEnriched ? _sentryLastPolled : null, SentryStatus)
                        && Reported(AppInsightsEnabled, _serviceLastPolled, AppInsightsStatus);

        if (everyone && judged.Count > 0 && OverallLevel == HealthLevel.Red
            && _announcedLevel is { } before && before != HealthLevel.Red)
        {
            ReleaseTile? release = tiles.FirstOrDefault(t => t.Level == HealthLevel.Red);
            if (release is not null)
                _notifications.ShowSummary(
                    "The shipped app needs acting on", release.Release.Label,
                    string.Join("; ", release.Reasons), release.Worst?.Permalink ?? "");
            else if (ServerTile is { } server)
                _notifications.ShowSummary(
                    "The server needs acting on", server.Worst?.Subject ?? "Server",
                    string.Join("; ", server.Reasons), server.Worst?.PortalUrl ?? "");
        }
        if (everyone && judged.Count > 0) _announcedLevel = OverallLevel;

        // Remembered once every source is in, so a launch reserves what the strip will hold.
        int lines = judged.Count;
        if (everyone && lines != _settings.NowStripLines)
        {
            _settings.NowStripLines = lines;
            _settings.Save();
        }
        NowStripLinesHeight = Math.Max(lines, everyone ? 0 : _settings.NowStripLines) * NowStripLineHeight;

        UpdateBadge();
    }

    /// <summary>Pull requests and builds waiting on the user: what the badge counts.</summary>
    private int AdoAttentionCount()
    {
        // Acknowledged items live in their own collection now, so priority lists are inherently non-acked.
        var prBadge = ReadyToMergePrs.Count
                    + FailedValidationPrs.Count(p => !p.IsApprovedByMe)
                    + UnstaffedPrs.Count(p => !p.IsApprovedByMe)
                    + AutoCompleteOffPrs.Count
                    + ReadyToReviewPrs.Count(p => !p.IsApprovedByMe);
        return prBadge + FailedBuilds.Count;
    }

    private async Task ConnectAsync()
    {
        ConnectionError = null;
        UnsubscribePollerEvents();
        _poller?.Dispose();

        _poller = new PollingService(_settings);

        _poller.PollCompleted += OnPollCompleted;
        _poller.NewPullRequestsDetected += OnNewPullRequestsDetected;
        _poller.NewBuildFailuresDetected += OnNewBuildFailuresDetected;
        _poller.SentryAlertsDetected += OnSentryAlertsDetected;
        _poller.SentryFailed += OnSentryFailed;
        _poller.SentryPolled += OnSentryPolled;
        _poller.AppInsightsPolled += OnAppInsightsPolled;
        _poller.AppInsightsSuppressed += OnAppInsightsSuppressed;
        _poller.AppInsightsUnreadable += OnAppInsightsUnreadable;
        _poller.AppInsightsFailed += OnAppInsightsFailed;
        _poller.NewServiceFindingsDetected += OnNewServiceFindingsDetected;
        _poller.StatusChanged += OnStatusChanged;
        _poller.ErrorOccurred += OnErrorOccurred;

        if (AdoEnabled) AdoStatus.Set(ConnectionState.Connecting);

        var ok = await _poller.StartAsync();

        // Running whether or not Azure DevOps signed in, since the other sources poll regardless.
        IsConnected = true;

        // A failure has already been reported through ErrorOccurred and set the state by now,
        // so only the success edge is left to record here.
        if (ok && AdoEnabled) AdoStatus.Set(ConnectionState.Connected);
    }

    private void OnPollCompleted(PollResult result)
        => Dispatcher.UIThread.Post(() =>
        {
            // A poll already under way when the source was turned off.
            if (AdoEnabled) HandlePollResult(result);
        });

    /// <summary>The marks already announced, by pull request and head, so each is announced once.</summary>
    private readonly HashSet<(int Id, string Head)> _announcedReady = [];

    /// <summary>Whether a poll has been seen, before which every ready pull request is already known.</summary>
    private bool _readyBaseline;

    /// <summary>
    /// A notification for each pull request that has become ready since the last poll, once per
    /// head. Those ready when Huginn starts are known already, so a restart announces none.
    /// </summary>
    private void AnnounceReadyToMerge(IEnumerable<PullRequestItem> ready)
    {
        List<PullRequestItem> fresh = [.. ready.Where(p => _announcedReady.Add((p.PullRequestId, p.HeadCommit)))];
        bool baseline = _readyBaseline;
        _readyBaseline = true;
        if (!baseline || fresh.Count == 0 || !NotifyPullRequests || !AdoEnabled) return;

        string web = _settings.GetWebBaseUrl();
        if (fresh.Count == 1)
        {
            PullRequestItem pr = fresh[0];
            _notifications.ShowSummary("✅ Ready to complete", $"!{pr.PullRequestId} {pr.Title}",
                pr.ReadyLine, pr.DevOpsUrl(web));
            return;
        }

        _notifications.ShowSummary("✅ Ready to complete", $"{fresh.Count} pull requests",
            Listing(fresh.Select(p => $"!{p.PullRequestId} {p.Title}"), fresh.Count), "");
    }

    private void OnNewPullRequestsDetected(List<PullRequestItem> prs)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!NotifyPullRequests || !AdoEnabled) return;

            if (prs.Count == 1)
            {
                PullRequestItem pr = prs[0];
                _notifications.ShowNewPullRequest(
                    pr.Title, pr.CreatedByName, pr.RepositoryName,
                    pr.DevOpsUrl(_settings.GetWebBaseUrl()));
                return;
            }

            _notifications.ShowSummary(
                "🛡️ PRs awaiting your review",
                $"{prs.Count} new since the last check",
                Listing(prs.Select(p => p.Title), prs.Count),
                "");
        });

    private void OnNewBuildFailuresDetected(List<BuildItem> builds)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!NotifyBuilds || !AdoEnabled) return;

            if (builds.Count == 1)
            {
                BuildItem build = builds[0];
                _notifications.ShowBuildFailed(
                    build.DefinitionName, build.BranchShortName, build.WebUrl);
                return;
            }

            _notifications.ShowSummary(
                "🔴 Builds failing",
                $"{builds.Count} pipelines",
                Listing(builds.Select(b => b.DefinitionName), builds.Count),
                "");
        });

    private void OnSentryAlertsDetected(SentryAlerts alerts)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!NotifyCrashes || !SentryEnabled) return;

            if (alerts.Total == 1)
            {
                SentryIssueItem issue = alerts.All.First();
                bool regressed = alerts.New.Count == 0;
                _notifications.ShowSentryIssue(
                    issue.Title, issue.ProjectSlug,
                    alerts.Escalations.Count == 1 ? $"grown to {Detail(issue)}" : Detail(issue),
                    issue.Permalink, regressed);
                return;
            }

            // The worst one by reach is named, because a bare count says nothing about whether
            // this is worth interrupting what you are doing.
            SentryIssueItem worst = alerts.All.OrderByDescending(i => i.UserCount).First();

            _notifications.ShowSummary(
                "🐛 Sentry",
                $"{alerts.Total} issues need attention",
                $"{Counts(alerts)} · worst: {worst.Title} ({worst.Impact})",
                worst.Permalink);
        });

    /// <summary>Reach plus the version it happened in, which is where triage starts.</summary>
    private static string Detail(SentryIssueItem issue) =>
        issue.HasRelease ? $"{issue.Impact} · {issue.ReleaseSummary}" : issue.Impact;

    /// <summary>Why the issues were raised, e.g. "3 new · 1 regressed".</summary>
    private static string Counts(SentryAlerts alerts)
    {
        List<string> parts = [];
        if (alerts.New.Count > 0) parts.Add($"{alerts.New.Count} new");
        if (alerts.Regressions.Count > 0) parts.Add($"{alerts.Regressions.Count} regressed");
        if (alerts.Escalations.Count > 0) parts.Add($"{alerts.Escalations.Count} worse");
        return string.Join(" · ", parts);
    }

    /// <summary>Names the first couple and counts the rest, so a summary still says what it is about.</summary>
    private static string Listing(IEnumerable<string> names, int total)
    {
        List<string> first = [.. names.Take(2)];
        return total > first.Count
            ? $"{string.Join(" · ", first)} · and {total - first.Count} more"
            : string.Join(" · ", first);
    }

    private void OnSentryFailed(string msg)
        => Dispatcher.UIThread.Post(() => SentryStatus.Set(
            msg.Contains("authentication", StringComparison.OrdinalIgnoreCase)
                ? ConnectionState.AuthFailed
                : ConnectionState.Error,
            msg));

    private void OnSentryPolled(List<SentryIssueItem> issues, bool isComplete, bool isEnriched)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!SentryEnabled) return;
            _lastSentryIssues = issues;
            _sentryEnriched = isEnriched;
            _sentryLastPolled = DateTimeOffset.Now;
            RebuildSentryList();

            var muted = issues.Count(i => _settings.IsSentryIssueMuted(i.Id));
            var active = issues.Count - muted;
            string window = $"seen in the last {SentryIssueItem.RecentWindow}";

            // A list cut short says so, because the issues it is missing are not resolved, only
            // unread, and the count would otherwise read as everything there is.
            string cut = isComplete ? "" : ", more not read";
            SentryStatus.Set(
                ConnectionState.Connected,
                active == 0 && muted == 0 ? $"Connected, nothing unresolved {window}"
                : muted == 0 ? $"Connected, {active} unresolved {window}{cut}"
                : $"Connected, {active} unresolved, {muted} muted, {window}{cut}");
        });

    private void OnAppInsightsPolled(List<ServiceFinding> findings)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!AppInsightsEnabled) return;
            _lastFindings = findings;
            _serviceLastPolled = DateTimeOffset.Now;
            RebuildServiceGroups();

            var active = findings.Count(f => !f.IsMuted && !f.IsStopped);
            AppInsightsStatus.Set(
                ConnectionState.Connected,
                active == 0
                    ? $"{AppInsightsAccount}, nothing wrong"
                    : $"{AppInsightsAccount}, {active} finding{(active == 1 ? "" : "s")}");
        });

    private void OnAppInsightsSuppressed(List<IgnoredSubject> suppressed)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!AppInsightsEnabled) return;
            _lastSuppressed = suppressed;
            SuppressedCount = suppressed.Count;

            foreach (ServiceSection section in ServiceSections)
                section.TooFewCount = suppressed.Count(i => i.TooFewRecorded && i.Kind == section.Kind);

            // Too thinly recorded to judge comes first: it is ours until shown otherwise, and the
            // pane links here to it, so it must not sink below scanner traffic past the cut.
            Sync(SuppressedSubjects, suppressed
                .OrderByDescending(i => i.TooFewRecorded)
                .ThenByDescending(i => i.Calls)
                .Take(50));

            SuppressedSummary = suppressed.Count == 0
                ? "Nothing was held back on the last check."
                : string.Create(System.Globalization.CultureInfo.GetCultureInfo("en-US"), $"{suppressed.Count:N0} operations held back, "
                  + $"{suppressed.Sum(i => i.Calls):N0} calls. Listed worst first.");
        });

    /// <summary>
    /// Records what could not be read, and says so where the findings are shown. A resource that
    /// could not be examined produces no findings, so silence here is indistinguishable from good
    /// news, which is the one thing a monitor must never be.
    /// </summary>
    private void OnAppInsightsUnreadable(List<UnreadableResource> unreadable)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!AppInsightsEnabled) return;
            Sync(UnreadableResources, unreadable);
            UnreadableCount = unreadable.Count;

            if (unreadable.Count == 0)
            {
                UnreadableSummary = "";
                return;
            }

            bool signIn = unreadable.Any(u => u.NeedsSignIn);
            string names = string.Join(", ", unreadable.Select(u => u.Name).Take(3))
                           + (unreadable.Count > 3 ? $" and {unreadable.Count - 3} more" : "");

            UnreadableSummary = signIn
                ? $"{unreadable.Count} resource{(unreadable.Count == 1 ? "" : "s")} could not be "
                  + $"checked: the Azure sign-in has expired. ({names})"
                : $"{unreadable.Count} resource{(unreadable.Count == 1 ? "" : "s")} could not be "
                  + $"checked. ({names})";

            AppInsightsStatus.Set(
                signIn ? ConnectionState.AuthFailed : ConnectionState.Error,
                UnreadableSummary);
        });

    private void OnAppInsightsFailed(string msg)
        => Dispatcher.UIThread.Post(() => AppInsightsStatus.Set(
            msg.Contains("signed in", StringComparison.OrdinalIgnoreCase)
                ? ConnectionState.AuthFailed
                : ConnectionState.Error,
            msg));

    private void OnNewServiceFindingsDetected(List<ServiceFinding> findings)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!NotifyServices || !AppInsightsEnabled) return;

            if (findings.Count == 1)
            {
                ServiceFinding finding = findings[0];
                _notifications.ShowServiceFinding(
                    finding.Subject, finding.ResourceName, finding.Detail);
                return;
            }

            List<string> resources = [.. findings.Select(f => f.ResourceName).Distinct()];

            _notifications.ShowSummary(
                "📉 Service problems",
                $"{findings.Count} new on {(resources.Count == 1 ? resources[0] : $"{resources.Count} resources")}",
                DescribeKinds(findings),
                "");
        });

    /// <summary>The status line speaks for Azure DevOps alone, so it is quiet while that is off.</summary>
    private void OnStatusChanged(string msg)
        => Dispatcher.UIThread.Post(() =>
        {
            if (AdoEnabled) StatusText = msg;
        });

    private void OnErrorOccurred(string msg)
        => Dispatcher.UIThread.Post(() =>
        {
            // A poll already under way when Azure DevOps was turned off. Refresh stays available
            // either way, since the other sources still answer it.
            if (!AdoEnabled) return;
            StatusText = $"⚠ {msg}";
            AdoStatus.Set(
                msg.Contains("auth", StringComparison.OrdinalIgnoreCase) || msg.Contains("PAT", StringComparison.Ordinal)
                    ? ConnectionState.AuthFailed
                    : ConnectionState.Error,
                msg);
        });

    /// <summary>Opens settings on the held-back list, for the link on the findings themselves.</summary>
    [RelayCommand]
    private void ShowSuppressed() => OpenSettingsOn(SettingsPage.HeldBack);

    [RelayCommand]
    private void OpenSettings() => OpenSettingsOn(PageNeedingAttention());

    [RelayCommand]
    private void OpenSentryTokenPage()
    {
        _settings.SentryRegionUrl = SentryRegionUrl?.Trim() ?? "";
        OpenUrl(_settings.GetSentryTokenPageUrl(), SentryStatus);
    }

    [RelayCommand]
    private void RestartNow() => UpdateService.Instance.ApplyAndRestart();

    private void UnsubscribePollerEvents()
    {
        if (_poller == null) return;
        _poller.PollCompleted -= OnPollCompleted;
        _poller.NewPullRequestsDetected -= OnNewPullRequestsDetected;
        _poller.NewBuildFailuresDetected -= OnNewBuildFailuresDetected;
        _poller.SentryAlertsDetected -= OnSentryAlertsDetected;
        _poller.SentryFailed -= OnSentryFailed;
        _poller.SentryPolled -= OnSentryPolled;
        _poller.AppInsightsPolled -= OnAppInsightsPolled;
        _poller.AppInsightsSuppressed -= OnAppInsightsSuppressed;
        _poller.AppInsightsUnreadable -= OnAppInsightsUnreadable;
        _poller.AppInsightsFailed -= OnAppInsightsFailed;
        _poller.NewServiceFindingsDetected -= OnNewServiceFindingsDetected;
        _poller.StatusChanged -= OnStatusChanged;
        _poller.ErrorOccurred -= OnErrorOccurred;
    }

    public void Dispose()
    {
        UpdateService.Instance.PropertyChanged -= OnUpdateServicePropertyChanged;
        if (App.AgentEndpoint != null) App.AgentEndpoint.Changed -= OnAgentEndpointChanged;
        UnsubscribePollerEvents();
        _poller?.Dispose();
        _badge?.Dispose();
        _refreshRequests?.Dispose();
        _investigationRequests?.Dispose();
        _investigationSweep?.Stop();
    }

    /// <summary>
    /// Watches for an agent asking for a poll. Without this a reader that finds the snapshot
    /// stale has no way to do anything about it but wait for the next scheduled poll.
    /// </summary>
    private void WatchForRefreshRequests()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.SettingsDir);

            _refreshRequests = new FileSystemWatcher(AppSettings.SettingsDir)
            {
                Filter = System.IO.Path.GetFileName(SnapshotStore.RefreshRequestPath),
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };

            _refreshRequests.Created += OnRefreshRequested;
            _refreshRequests.Changed += OnRefreshRequested;
        }
        catch (Exception ex)
        {
            // Monitoring still works without it; only the agent-triggered refresh is lost.
            Log.Warn($"Could not watch for agent refresh requests: {ex.Message}");
        }
    }

    private void OnRefreshRequested(object? sender, FileSystemEventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            // Consume it first: a write that arrives while the poll runs should ask again, and a
            // file left behind would re-trigger on every restart.
            try { File.Delete(SnapshotStore.RefreshRequestPath); } catch { }

            if (!IsRefreshing) RefreshCommand.Execute(null);
        });

    /// <summary>
    /// Watches for an agent asking why one finding is happening. Answering means querying
    /// Application Insights, which only this process is signed in to do.
    /// </summary>
    private void WatchForInvestigationRequests()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.SettingsDir);

            // Whatever was asked while Huginn was closed has long been given up on.
            InvestigationStore.DiscardOlderThan(TimeSpan.Zero);

            _investigationRequests = new FileSystemWatcher(AppSettings.SettingsDir)
            {
                Filter = InvestigationStore.RequestFilter,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };

            _investigationRequests.Created += OnInvestigationRequested;
            _investigationRequests.Changed += OnInvestigationRequested;

            // The request is written through a temporary file, and arriving under its real name
            // is a rename rather than a create. Without this the watcher never fires.
            _investigationRequests.Renamed += OnInvestigationRequested;

            // A watcher can fire while the file is still arriving, read nothing, and never fire
            // again for it, which questions asked together are prone to. So whatever is waiting
            // is also looked for every few seconds.
            _investigationSweep = new DispatcherTimer(
                TimeSpan.FromSeconds(2), DispatcherPriority.Background,
                (_, _) => AnswerPendingInvestigations());
            _investigationSweep.Start();
        }
        catch (Exception ex)
        {
            // Monitoring still works without it; only the agent-triggered drill-down is lost.
            Log.Warn($"Could not watch for agent investigation requests: {ex.Message}");
        }
    }

    private DispatcherTimer? _investigationSweep;

    private void OnInvestigationRequested(object? sender, FileSystemEventArgs e)
        => Dispatcher.UIThread.Post(AnswerPendingInvestigations);

    /// <summary>
    /// Answers every question waiting, not only the one an event named. Each is taken off disk
    /// before the first await, so two passes on the UI thread never answer one twice.
    /// </summary>
    private void AnswerPendingInvestigations()
    {
        try
        {
            foreach (string path in Directory.EnumerateFiles(
                         AppSettings.SettingsDir, InvestigationStore.RequestFilter))
            {
                _ = AnswerInvestigationAsync(path);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not look for agent investigation requests: {ex.Message}");
        }
    }

    /// <summary>
    /// Answers one drill-down request. Every outcome writes an answer, including the ones that
    /// explain why there is none: the asker is waiting on a file and cannot tell a refusal from
    /// a Huginn that is not running.
    /// </summary>
    private async Task AnswerInvestigationAsync(string path)
    {
        JsonObject? request = InvestigationStore.Read(path);

        // Consume it first, so a failure cannot leave a request that re-fires on every start.
        // One write raises several events, and only the first finds anything to read.
        if (request == null) return;
        InvestigationStore.Discard(path);

        if (request["id"]?.GetValue<string>() is not { Length: > 0 } id) return;

        string subject = Ask(request, "subject");
        string resource = Ask(request, "resource");
        string kind = Ask(request, "kind");

        // By id rather than by spelling: the snapshot the agent read may show a route in the
        // spelling it had a poll ago.
        if (!AppInsightsEnabled)
        {
            InvestigationStore.Answer(id,
                "Application Insights is turned off in Huginn's settings, so Huginn holds no service "
                + "findings to drill into.");
            return;
        }

        ServiceFinding? finding = _lastFindings.FirstOrDefault(f =>
            f.Id == ServiceFinding.IdFor(f.AppId, f.Kind, subject)
            && (resource.Length == 0
                || string.Equals(f.ResourceName, resource, StringComparison.OrdinalIgnoreCase))
            && (kind.Length == 0
                || string.Equals(f.Kind.ToString(), kind, StringComparison.OrdinalIgnoreCase)));

        if (finding == null)
        {
            InvestigationStore.Answer(id,
                $"\"{subject}\" is not among the findings Huginn currently holds, so there is "
                + "nothing to drill into. It may have cleared, or been muted or ignored since "
                + "the snapshot was read.");
            return;
        }

        var signIn = new AzureSignIn(
            "appinsights", _settings.AppInsightsTenantId, _settings.AppInsightsClientId);

        if (!signIn.HasStoredAccount)
        {
            InvestigationStore.Answer(id,
                "Huginn is not signed in to Azure, so it cannot query Application Insights.");
            return;
        }

        string answer;
        try
        {
            answer = await _investigations.AnswerAsync(finding.Id, () => InvestigateAsync(finding, signIn));
        }
        catch (InvestigationIncompleteException ex)
        {
            answer = ex.Report;
        }
        catch (Exception ex)
        {
            answer = $"Huginn could not run the queries: {ex.Message}";
        }

        InvestigationStore.Answer(id, answer);
        InvestigationStore.DiscardOlderThan(InvestigationsKeptFor);
    }

    /// <summary>
    /// Runs the drill-down queries. A failure is thrown rather than answered, so the cache keeps
    /// it only briefly, for an agent that stopped waiting to collect, and then runs them again.
    /// </summary>
    private static async Task<string> InvestigateAsync(ServiceFinding finding, AzureSignIn signIn)
    {
        Stopwatch timer = Stopwatch.StartNew();
        Log.Info($"Investigating {finding.Kind} {finding.Subject}");

        try
        {
            using var cts = new CancellationTokenSource(InvestigationTimeout);

            // Never prompts. A browser window opening because an agent asked a question is not
            // something the person at the keyboard asked for.
            var (credential, _) = await signIn.GetCredentialAsync(allowPrompt: false, cts.Token);
            using var client = new AppInsightsApiClient(credential);

            string answer = await Investigation.RunAsync(finding, client, cts.Token);
            Log.Info($"Investigated {finding.Subject} in {timer.Elapsed.TotalSeconds:N1}s");
            return answer;
        }
        catch (Exception ex)
        {
            Log.Warn($"Investigation of {finding.Subject} failed after "
                     + $"{timer.Elapsed.TotalSeconds:N1}s: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// How long a drill-down may take before the asker is told it did not work. Longer than an
    /// agent's client may wait, since the answer is kept for the agent to collect by asking again.
    /// </summary>
    private static readonly TimeSpan InvestigationTimeout = TimeSpan.FromMinutes(3);

    /// <summary>How long an answer is handed out again rather than run afresh.</summary>
    private static readonly TimeSpan InvestigationsKeptFor = TimeSpan.FromMinutes(10);

    private readonly InvestigationCache _investigations = new(InvestigationsKeptFor);

    private static string Ask(JsonObject request, string name) =>
        request[name]?.GetValue<string>() ?? "";
}
