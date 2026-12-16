using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class TeamSettingsTests
{
    /// <summary>Every setting kept for one person alone. A new setting belongs here or among the shared ones.</summary>
    private static readonly string[] Personal =
    [
        nameof(AppSettings.PollIntervalMinutes), nameof(AppSettings.SentryPollIntervalMinutes),
        nameof(AppSettings.AppInsightsPollIntervalMinutes), nameof(AppSettings.ReleasedFixesSeen),
        nameof(AppSettings.NowStripLines), nameof(AppSettings.MutedSentryIssues),
        nameof(AppSettings.FlaggedSentryIssues), nameof(AppSettings.KnownSentryIssues),
        nameof(AppSettings.KnownSentryRegressions), nameof(AppSettings.AssignedSentryIssues),
        nameof(AppSettings.SentryCheckedAt), nameof(AppSettings.MutedFindings), nameof(AppSettings.FlaggedFindings),
        nameof(AppSettings.WindowX), nameof(AppSettings.WindowY), nameof(AppSettings.WindowWidth),
        nameof(AppSettings.WindowHeight), nameof(AppSettings.WindowState), nameof(AppSettings.MonitorMyBuilds),
        nameof(AppSettings.AcknowledgedBuildIds), nameof(AppSettings.AcknowledgedPrIds),
        nameof(AppSettings.ExplainPortalView), nameof(AppSettings.RankSentryByAllTime),
        nameof(AppSettings.AdoEnabled), nameof(AppSettings.SentryEnabled), nameof(AppSettings.AppInsightsEnabled),
        nameof(AppSettings.FocusedPane), nameof(AppSettings.NotifyPullRequests), nameof(AppSettings.NotifyBuilds),
        nameof(AppSettings.NotifyCrashes), nameof(AppSettings.NotifyServices), nameof(AppSettings.AgentToken),
    ];

    private sealed class Vault : ICredentialStore
    {
        public Dictionary<string, string> Secrets { get; } = [];
        public string? Get(string targetName) => Secrets.GetValueOrDefault(targetName);
        public bool Set(string targetName, string secret, string? userName = null) { Secrets[targetName] = secret; return true; }
        public bool Delete(string targetName) => Secrets.Remove(targetName);
    }

    private static AppSettings Team(ICredentialStore? store = null) => new(store ?? new NoCredentials())
    {
        Organization = "contoso",
        Project = "Fabrikam",
        WatchedPipelineIds = [12, 34],
        ReadyMayWaitOn = ["Minimum number of reviewers"],
        SentryOrganization = "contoso",
        SentryRegionUrl = "https://de.sentry.io",
        WatchedSentryProjects = ["mobile-app"],
        SentryReleasedBranch = "app/release",
        SentryReleaseCutDay = DayOfWeek.Thursday,
        SentryEnvironment = "production",
        AppInsightsTenantId = "tenant-1",
        AppInsightsClientId = "client-1",
        WatchedAppInsights = new() { ["app-1"] = "/subscriptions/s/web-prod" },
        AppInsightsRoles = new() { ["app-1"] = ["mobile"] },
        AppInsightsWindowMinutes = 360,
        ActiveUsersMetric = "app.active_users",
        CallerGaveUpCodes = [499, 498],
        DeployRepository = "Fabrikam",
        DeployTagPrefixes = ["prod-release/", "prod-hotfix/"],
        IgnoredSubjects = ["GET /health*"],
        AlwaysShownSubjects = ["POST /login"],
    };

    [Fact]
    public void Every_setting_is_either_shared_or_kept_personal()
    {
        string[] all =
        [
            .. typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.SetMethod is not null && p.GetMethod is not null)
                .Select(p => p.Name),
        ];

        Assert.Empty(all.Except(TeamSettings.SharedNames).Except(Personal));
        Assert.Empty(TeamSettings.SharedNames.Intersect(Personal));
        Assert.Empty(TeamSettings.SharedNames.Except(all));
    }

    [Fact]
    public void An_export_carries_no_token_and_nothing_personal()
    {
        Vault vault = new();
        AppSettings settings = Team(vault);
        settings.SetPat("pat-secret-value");
        settings.SetSentryToken("sentry-secret-value");
        string agentToken = settings.EnsureAgentToken();
        settings.MutedFindings["finding-1"] = 3;
        settings.FlaggedSentryIssues["issue-1"] = "mine";
        settings.WindowX = 1234;
        settings.NotifyBuilds = false;

        string json = TeamSettings.From(settings).ToJson();

        Assert.DoesNotContain("pat-secret-value", json);
        Assert.DoesNotContain("sentry-secret-value", json);
        Assert.DoesNotContain(agentToken, json);
        Assert.DoesNotContain("finding-1", json);
        Assert.DoesNotContain("issue-1", json);
        Assert.DoesNotContain("1234", json);
        Assert.DoesNotContain("notify", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"huginn\": \"huginn-team-settings\"", json);
        Assert.Contains("\"sentryReleaseCutDay\": \"Thursday\"", json);
    }

    [Fact]
    public void An_import_takes_the_team_settings_and_keeps_the_receivers_own()
    {
        string json = TeamSettings.From(Team()).ToJson();
        AppSettings receiver = new(new NoCredentials()) { NotifyCrashes = false };
        receiver.MutedFindings["mine"] = 1;

        TeamSettings shared = TeamSettings.Parse(json, out string error)!;
        Assert.Equal("", error);
        shared.ApplyTo(receiver);

        Assert.Equal(TeamSettings.From(Team()).ToJson(), TeamSettings.From(receiver).ToJson());
        Assert.False(receiver.NotifyCrashes);
        Assert.Equal(1, receiver.MutedFindings["mine"]);
    }

    [Fact]
    public void What_the_sender_left_empty_or_default_never_changes_the_receiver()
    {
        AppSettings sender = new(new NoCredentials()) { Organization = "contoso", CallerGaveUpCodes = [] };
        AppSettings receiver = Team();

        TeamSettings shared = TeamSettings.Parse(TeamSettings.From(sender).ToJson(), out _)!;
        Assert.Empty(shared.ChangesTo(receiver));
        shared.ApplyTo(receiver);

        Assert.Equal("contoso", receiver.SentryOrganization);
        Assert.Equal([499, 498], receiver.CallerGaveUpCodes);
        Assert.Equal(DayOfWeek.Thursday, receiver.SentryReleaseCutDay);
        Assert.Equal([12, 34], receiver.WatchedPipelineIds);
        Assert.Equal("https://de.sentry.io", receiver.SentryRegionUrl);
        Assert.Equal(360, receiver.AppInsightsWindowMinutes);
        Assert.Equal(["GET /health*"], receiver.IgnoredSubjects);
    }

    [Theory]
    [InlineData("hello", "This is not a Huginn settings export.")]
    [InlineData("""{ "organization": "x" }""", "This is not a Huginn settings export.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 2 }""", "This export is version 2, from a newer Huginn. Update Huginn to import it.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "appInsightsWindowMinutes": 240 }""", "The export's Application Insights window is not one Huginn offers.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "sentryRegionUrl": "https://sentry.example.com" }""", "The export's Sentry region is not a sentry.io address. A self-hosted Sentry is typed under Settings, Sentry.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "sentryRegionUrl": "http://de.sentry.io" }""", "The export's Sentry region is not a sentry.io address. A self-hosted Sentry is typed under Settings, Sentry.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "sentryRegionUrl": "https://sentry.io.example.com" }""", "The export's Sentry region is not a sentry.io address. A self-hosted Sentry is typed under Settings, Sentry.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "ignoredSubjects": [null] }""", "The export holds an empty entry, so it was edited or cut short.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "alwaysShownSubjects": [null] }""", "The export holds an empty entry, so it was edited or cut short.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "readyMayWaitOn": [null] }""", "The export holds an empty entry, so it was edited or cut short.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "watchedSentryProjects": [null] }""", "The export holds an empty entry, so it was edited or cut short.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "deployTagPrefixes": [null] }""", "The export holds an empty entry, so it was edited or cut short.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "watchedAppInsights": { "app-1": null } }""", "The export holds an empty entry, so it was edited or cut short.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "appInsightsRoles": { "app-1": null } }""", "The export holds an empty entry, so it was edited or cut short.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "appInsightsRoles": { "app-1": [null] } }""", "The export holds an empty entry, so it was edited or cut short.")]
    [InlineData("""{ "huginn": "huginn-team-settings", "version": 1, "sentryReleaseCutDay": 9 }""", "The export's release cut day is not a day of the week.")]
    public void Text_that_is_not_an_export_is_refused_with_the_reason(string text, string expected)
    {
        Assert.Null(TeamSettings.Parse(text, out string error));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void The_preview_lists_only_what_would_change()
    {
        AppSettings receiver = Team();
        receiver.Project = "Other";
        receiver.WatchedPipelineIds = [34, 56];
        receiver.WatchedAppInsights = new() { ["app-1"] = "/subscriptions/s/web-prod" };
        receiver.SentryReleaseCutDay = null;

        TeamSettings shared = TeamSettings.Parse(TeamSettings.From(Team()).ToJson(), out _)!;
        IReadOnlyList<TeamSettingChange> changes = shared.ChangesTo(receiver);

        Assert.Equal(
            [
                new TeamSettingChange("Azure DevOps project", "Other", "Fabrikam"),
                new TeamSettingChange("Watched pipelines", "2 pipelines", "2 pipelines"),
                new TeamSettingChange("Release cut day", "not set", "Thursday"),
            ],
            changes);
    }

    [Fact]
    public void Explicit_empty_values_never_blank_the_receiver()
    {
        const string json = """
            {
              "huginn": "huginn-team-settings", "version": 1,
              "organization": "", "project": "  ",
              "watchedPipelineIds": [], "readyMayWaitOn": [], "callerGaveUpCodes": [],
              "watchedSentryProjects": [], "deployTagPrefixes": [],
              "watchedAppInsights": {}, "appInsightsRoles": {},
              "ignoredSubjects": [], "alwaysShownSubjects": []
            }
            """;
        AppSettings receiver = Team();
        string before = TeamSettings.From(receiver).ToJson();

        TeamSettings shared = TeamSettings.Parse(json, out string error)!;
        Assert.Equal("", error);
        Assert.Empty(shared.ChangesTo(receiver));
        shared.ApplyTo(receiver);

        Assert.Equal(before, TeamSettings.From(receiver).ToJson());
    }

    [Fact]
    public void A_self_hosted_sentry_region_is_left_out_of_the_export()
    {
        AppSettings sender = Team();
        sender.SentryRegionUrl = "https://sentry.example.com";

        string json = TeamSettings.From(sender).ToJson();

        Assert.DoesNotContain("sentry.example.com", json);
        Assert.NotNull(TeamSettings.Parse(json, out _));
    }

    [Fact]
    public void Resources_without_services_clear_the_services_the_receiver_had_narrowed()
    {
        AppSettings sender = Team();
        sender.WatchedAppInsights = new() { ["app-1"] = "/subscriptions/s/web-prod", ["app-2"] = "/subscriptions/s/api-prod" };
        sender.AppInsightsRoles = [];
        AppSettings receiver = Team();

        TeamSettings shared = TeamSettings.Parse(TeamSettings.From(sender).ToJson(), out _)!;
        Assert.Contains(new TeamSettingChange("Services per resource", "1 service", "0 services"), shared.ChangesTo(receiver));
        shared.ApplyTo(receiver);

        Assert.Empty(receiver.AppInsightsRoles);
    }

    [Fact]
    public void Always_shown_subjects_are_added_to_the_receivers_and_never_removed()
    {
        AppSettings sender = Team();
        sender.IgnoredSubjects = ["GET /internal*"];
        sender.AlwaysShownSubjects = ["GET /api/rare-report"];
        AppSettings receiver = Team();

        TeamSettings shared = TeamSettings.Parse(TeamSettings.From(sender).ToJson(), out _)!;
        Assert.Contains(new TeamSettingChange("Always shown", "POST /login", "POST /login, GET /api/rare-report"), shared.ChangesTo(receiver));
        shared.ApplyTo(receiver);

        Assert.Equal(["POST /login", "GET /api/rare-report"], receiver.AlwaysShownSubjects);
    }

    [Fact]
    public void Held_back_subjects_without_exceptions_keep_the_receivers_own()
    {
        AppSettings sender = Team();
        sender.IgnoredSubjects = ["GET /internal*"];
        sender.AlwaysShownSubjects = [];
        AppSettings receiver = Team();

        TeamSettings shared = TeamSettings.Parse(TeamSettings.From(sender).ToJson(), out _)!;
        Assert.DoesNotContain(shared.ChangesTo(receiver), c => c.Setting == "Always shown");
        shared.ApplyTo(receiver);

        Assert.Equal(["POST /login"], receiver.AlwaysShownSubjects);
    }
}
