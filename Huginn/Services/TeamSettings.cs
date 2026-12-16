using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Huginn.Services;

/// <summary>
/// The settings a team shares: where to connect, what to watch and how to read it. Never a token,
/// and nothing one person set for themselves, such as mutes, flags, notifications or the window position.
/// </summary>
/// <remarks>
/// A field is shared only when it is listed here, so a setting added later stays private until
/// someone decides otherwise. An export leaves out what is empty or the default, and an import
/// applies only what the export holds, so sharing never blanks a setting the receiver has, nor
/// resets one to its default. The resources and their services only mean something together, so
/// they are applied as one. Always-shown subjects are added to the receiver's and never removed,
/// since each one only ever shows more.
/// </remarks>
public sealed partial class TeamSettings
{
    /// <summary>Marks text as a Huginn export, so pasting anything else is refused rather than read as nothing.</summary>
    public const string Kind = "huginn-team-settings";

    public string? Huginn { get; set; }
    public int Version { get; set; }

    public string? Organization { get; set; }
    public string? Project { get; set; }
    public List<int>? WatchedPipelineIds { get; set; }
    public List<string>? ReadyMayWaitOn { get; set; }

    public string? SentryOrganization { get; set; }
    public string? SentryRegionUrl { get; set; }
    public List<string>? WatchedSentryProjects { get; set; }
    public string? SentryReleasedBranch { get; set; }
    public DayOfWeek? SentryReleaseCutDay { get; set; }
    public string? SentryEnvironment { get; set; }

    public string? AppInsightsTenantId { get; set; }
    public string? AppInsightsClientId { get; set; }
    public Dictionary<string, string>? WatchedAppInsights { get; set; }
    public Dictionary<string, List<string>>? AppInsightsRoles { get; set; }
    public int? AppInsightsWindowMinutes { get; set; }
    public string? ActiveUsersMetric { get; set; }
    public List<int>? CallerGaveUpCodes { get; set; }
    public string? DeployRepository { get; set; }
    public List<string>? DeployTagPrefixes { get; set; }

    public List<string>? IgnoredSubjects { get; set; }
    public List<string>? AlwaysShownSubjects { get; set; }

    /// <summary>The names of the <see cref="AppSettings"/> properties an export carries.</summary>
    public static IReadOnlyList<string> SharedNames => [.. Fields.Select(f => f.Name)];

    /// <summary>What <paramref name="settings"/> would share, leaving out what is empty or still the default.</summary>
    public static TeamSettings From(AppSettings settings)
    {
        AppSettings defaults = new(new NoCredentials());
        TeamSettings shared = new() { Huginn = Kind, Version = 1 };
        foreach (Field field in Fields)
        {
            if (field.OwnKeyOf(settings) != field.OwnKeyOf(defaults)) field.Export(settings, shared);
        }
        return shared;
    }

    public string ToJson() => JsonSerializer.Serialize(this, TeamSettingsJsonContext.Default.TeamSettings);

    /// <summary>Reads an export, or says why the text is not one.</summary>
    public static TeamSettings? Parse(string text, out string error)
    {
        TeamSettings? shared;
        try
        {
            shared = JsonSerializer.Deserialize(text.Trim(), TeamSettingsJsonContext.Default.TeamSettings);
        }
        catch (JsonException)
        {
            shared = null;
        }

        if (shared?.Huginn != Kind)
        {
            error = "This is not a Huginn settings export.";
            return null;
        }
        if (shared.Version != 1)
        {
            error = $"This export is version {shared.Version}, from a newer Huginn. Update Huginn to import it.";
            return null;
        }
        if (shared.AppInsightsWindowMinutes is { } minutes && !AppSettings.AppInsightsWindowChoices.Contains(minutes))
        {
            error = "The export's Application Insights window is not one Huginn offers.";
            return null;
        }
        if (shared.SentryRegionUrl is { } region && !string.IsNullOrWhiteSpace(region) && !IsSentryRegion(region))
        {
            // The receiver's Sentry token goes to this address, so only Sentry's own hosts are taken.
            error = "The export's Sentry region is not a sentry.io address. A self-hosted Sentry is typed under Settings, Sentry.";
            return null;
        }
        if (shared.HoldsEmptyEntry())
        {
            error = "The export holds an empty entry, so it was edited or cut short.";
            return null;
        }
        if (shared.SentryReleaseCutDay is { } day && !Enum.IsDefined(day))
        {
            error = "The export's release cut day is not a day of the week.";
            return null;
        }

        error = "";
        return shared;
    }

    /// <summary>Whether <paramref name="url"/> is an https address on sentry.io or one of its regions.</summary>
    public static bool IsSentryRegion(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0
        && (uri.Host.Equals("sentry.io", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".sentry.io", StringComparison.OrdinalIgnoreCase));

    private bool HoldsEmptyEntry()
    {
        List<string>?[] lists = [ReadyMayWaitOn, WatchedSentryProjects, DeployTagPrefixes, IgnoredSubjects, AlwaysShownSubjects];
        return lists.Any(l => l?.Any(e => e is null) == true)
            || WatchedAppInsights?.Values.Any(v => v is null) == true
            || AppInsightsRoles?.Values.Any(v => v is null || v.Any(e => e is null)) == true;
    }

    /// <summary>Each setting the import would change, as it is now and as it would be.</summary>
    public IReadOnlyList<TeamSettingChange> ChangesTo(AppSettings settings) =>
        [.. Fields.Select(f => f.Change(this, settings)).OfType<TeamSettingChange>()];

    /// <summary>Takes every setting the export holds. The caller saves.</summary>
    public void ApplyTo(AppSettings settings)
    {
        foreach (Field field in Fields) field.Apply(this, settings);
    }

    private static readonly Field[] Fields =
    [
        Text("Organization", "Azure DevOps organization", t => t.Organization, s => s.Organization, (s, v) => s.Organization = v, (t, v) => t.Organization = v),
        Text("Project", "Azure DevOps project", t => t.Project, s => s.Project, (s, v) => s.Project = v, (t, v) => t.Project = v),
        Ids("WatchedPipelineIds", "Watched pipelines", "pipeline", t => t.WatchedPipelineIds, s => s.WatchedPipelineIds, (s, v) => s.WatchedPipelineIds = v, (t, v) => t.WatchedPipelineIds = v),
        Strings("ReadyMayWaitOn", "Policies exempt from Ready to complete", t => t.ReadyMayWaitOn, s => s.ReadyMayWaitOn, (s, v) => s.ReadyMayWaitOn = v, (t, v) => t.ReadyMayWaitOn = v),

        Text("SentryOrganization", "Sentry organization", t => t.SentryOrganization, s => s.SentryOrganization, (s, v) => s.SentryOrganization = v, (t, v) => t.SentryOrganization = v),
        Text("SentryRegionUrl", "Sentry region", t => t.SentryRegionUrl, s => s.SentryRegionUrl, (s, v) => s.SentryRegionUrl = v,
            (t, v) => t.SentryRegionUrl = v is not null && IsSentryRegion(v) ? v : null),
        Strings("WatchedSentryProjects", "Sentry projects", t => t.WatchedSentryProjects, s => s.WatchedSentryProjects, (s, v) => s.WatchedSentryProjects = v, (t, v) => t.WatchedSentryProjects = v),
        Text("SentryReleasedBranch", "Released branch", t => t.SentryReleasedBranch, s => s.SentryReleasedBranch, (s, v) => s.SentryReleasedBranch = v, (t, v) => t.SentryReleasedBranch = v),
        new Field(
            "SentryReleaseCutDay", "Release cut day",
            t => t.SentryReleaseCutDay?.ToString(),
            s => s.SentryReleaseCutDay?.ToString() ?? "",
            (t, s) => { if (t.SentryReleaseCutDay is { } day) s.SentryReleaseCutDay = day; },
            (s, t) => t.SentryReleaseCutDay = s.SentryReleaseCutDay),
        Text("SentryEnvironment", "Sentry environment", t => t.SentryEnvironment, s => s.SentryEnvironment, (s, v) => s.SentryEnvironment = v, (t, v) => t.SentryEnvironment = v),

        Text("AppInsightsTenantId", "Azure tenant", t => t.AppInsightsTenantId, s => s.AppInsightsTenantId, (s, v) => s.AppInsightsTenantId = v, (t, v) => t.AppInsightsTenantId = v),
        Text("AppInsightsClientId", "Azure client id", t => t.AppInsightsClientId, s => s.AppInsightsClientId, (s, v) => s.AppInsightsClientId = v, (t, v) => t.AppInsightsClientId = v),
        new Field(
            "WatchedAppInsights", "Application Insights resources",
            t => t.WatchedAppInsights is { Count: > 0 } w ? Count(w.Count, "resource") : null,
            s => Count(s.WatchedAppInsights.Count, "resource"),
            (t, s) => { if (t.WatchedAppInsights is { Count: > 0 } w) s.WatchedAppInsights = new(w); },
            (s, t) => t.WatchedAppInsights = s.WatchedAppInsights.Count > 0 ? new(s.WatchedAppInsights) : null,
            t => Key(t.WatchedAppInsights),
            s => Key(s.WatchedAppInsights)),
        // Follows the resources: an export naming resources without services means every service.
        new Field(
            "AppInsightsRoles", "Services per resource",
            t => t.CarriesResources ? Count((t.AppInsightsRoles ?? []).Values.Sum(v => v.Count), "service") : null,
            s => Count(s.AppInsightsRoles.Values.Sum(v => v.Count), "service"),
            (t, s) => { if (t.CarriesResources) s.AppInsightsRoles = (t.AppInsightsRoles ?? []).ToDictionary(e => e.Key, e => new List<string>(e.Value)); },
            (s, t) => t.AppInsightsRoles = s.AppInsightsRoles.Count > 0 ? s.AppInsightsRoles.ToDictionary(e => e.Key, e => new List<string>(e.Value)) : null,
            t => t.CarriesResources ? Key(t.AppInsightsRoles?.ToDictionary(e => e.Key, e => string.Join(",", e.Value))) ?? "" : null,
            s => Key(s.AppInsightsRoles.ToDictionary(e => e.Key, e => string.Join(",", e.Value))) ?? ""),
        new Field(
            "AppInsightsWindowMinutes", "Application Insights window",
            t => t.AppInsightsWindowMinutes is { } m ? $"{m} min" : null,
            s => $"{s.AppInsightsWindowMinutes} min",
            (t, s) => { if (t.AppInsightsWindowMinutes is { } m) s.AppInsightsWindowMinutes = m; },
            (s, t) => t.AppInsightsWindowMinutes = s.AppInsightsWindowMinutes),
        Text("ActiveUsersMetric", "Active people metric", t => t.ActiveUsersMetric, s => s.ActiveUsersMetric, (s, v) => s.ActiveUsersMetric = v, (t, v) => t.ActiveUsersMetric = v),
        new Field(
            "CallerGaveUpCodes", "Caller gave up codes",
            t => t.CallerGaveUpCodes is { Count: > 0 } c ? string.Join(", ", c) : null,
            s => string.Join(", ", s.CallerGaveUpCodes),
            (t, s) => { if (t.CallerGaveUpCodes is { Count: > 0 } c) s.CallerGaveUpCodes = [.. c]; },
            (s, t) => t.CallerGaveUpCodes = s.CallerGaveUpCodes.Count > 0 ? [.. s.CallerGaveUpCodes] : null),
        Text("DeployRepository", "Deploy repository", t => t.DeployRepository, s => s.DeployRepository, (s, v) => s.DeployRepository = v, (t, v) => t.DeployRepository = v),
        Strings("DeployTagPrefixes", "Deploy tags", t => t.DeployTagPrefixes, s => s.DeployTagPrefixes, (s, v) => s.DeployTagPrefixes = v, (t, v) => t.DeployTagPrefixes = v),

        Strings("IgnoredSubjects", "Held back", t => t.IgnoredSubjects, s => s.IgnoredSubjects, (s, v) => s.IgnoredSubjects = v, (t, v) => t.IgnoredSubjects = v),
        new Field(
            "AlwaysShownSubjects", "Always shown",
            t => t.AlwaysShownSubjects is { Count: > 0 } a ? string.Join(", ", a) : null,
            s => string.Join(", ", s.AlwaysShownSubjects),
            (t, s) => { if (t.AlwaysShownSubjects is { Count: > 0 }) s.AlwaysShownSubjects = AlwaysShownAfter(t, s); },
            (s, t) => t.AlwaysShownSubjects = s.AlwaysShownSubjects.Count > 0 ? [.. s.AlwaysShownSubjects] : null,
            Merged: (t, s) => t.AlwaysShownSubjects is { Count: > 0 } ? string.Join(", ", AlwaysShownAfter(t, s)) : null),
    ];

    private bool CarriesResources => WatchedAppInsights is { Count: > 0 } || AppInsightsRoles is { Count: > 0 };

    /// <summary>The receiver's always-shown subjects with the export's added after them.</summary>
    private static List<string> AlwaysShownAfter(TeamSettings shared, AppSettings settings) =>
        [.. settings.AlwaysShownSubjects.Concat(shared.AlwaysShownSubjects ?? []).Distinct(StringComparer.Ordinal)];

    private static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";

    /// <summary>Compares a dictionary by content, whatever order its entries come in.</summary>
    private static string? Key(Dictionary<string, string>? map) =>
        map is { Count: > 0 }
            ? string.Join("\n", map.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}"))
            : null;

    private static Field Text(
        string name, string label,
        Func<TeamSettings, string?> shared, Func<AppSettings, string> own,
        Action<AppSettings, string> set, Action<TeamSettings, string?> export) =>
        new(name, label,
            t => string.IsNullOrWhiteSpace(shared(t)) ? null : shared(t)!.Trim(),
            s => own(s),
            (t, s) => { if (!string.IsNullOrWhiteSpace(shared(t))) set(s, shared(t)!.Trim()); },
            (s, t) => export(t, string.IsNullOrWhiteSpace(own(s)) ? null : own(s).Trim()));

    private static Field Strings(
        string name, string label,
        Func<TeamSettings, List<string>?> shared, Func<AppSettings, List<string>> own,
        Action<AppSettings, List<string>> set, Action<TeamSettings, List<string>?> export) =>
        new(name, label,
            t => shared(t) is { Count: > 0 } v ? string.Join(", ", v) : null,
            s => string.Join(", ", own(s)),
            (t, s) => { if (shared(t) is { Count: > 0 } v) set(s, [.. v]); },
            (s, t) => export(t, own(s).Count > 0 ? [.. own(s)] : null));

    private static Field Ids(
        string name, string label, string noun,
        Func<TeamSettings, List<int>?> shared, Func<AppSettings, List<int>> own,
        Action<AppSettings, List<int>> set, Action<TeamSettings, List<int>?> export) =>
        new(name, label,
            t => shared(t) is { Count: > 0 } v ? Count(v.Count, noun) : null,
            s => Count(own(s).Count, noun),
            (t, s) => { if (shared(t) is { Count: > 0 } v) set(s, [.. v]); },
            (s, t) => export(t, own(s).Count > 0 ? [.. own(s)] : null),
            t => shared(t) is { Count: > 0 } v ? string.Join(",", v.Order()) : null,
            s => string.Join(",", own(s).Order()));

    /// <summary>
    /// One shared setting. <c>Shared</c> is null when the export does not hold it. Two values are
    /// the same when their keys match, which defaults to what is shown, so a list of ids shown as a
    /// count still notices a different set of the same size. <c>Merged</c>, for a setting the
    /// import adds to, gives the value it would end up with.
    /// </summary>
    private sealed record Field(
        string Name,
        string Label,
        Func<TeamSettings, string?> Shared,
        Func<AppSettings, string> Own,
        Action<TeamSettings, AppSettings> Apply,
        Action<AppSettings, TeamSettings> Export,
        Func<TeamSettings, string?>? SharedKey = null,
        Func<AppSettings, string?>? OwnKey = null,
        Func<TeamSettings, AppSettings, string?>? Merged = null)
    {
        public string? OwnKeyOf(AppSettings settings) => (OwnKey ?? (s => Own(s)))(settings);

        public TeamSettingChange? Change(TeamSettings shared, AppSettings settings)
        {
            if ((Merged is null ? Shared(shared) : Merged(shared, settings)) is not { } after) return null;
            string? newKey = Merged is null ? (SharedKey ?? Shared)(shared) : after;
            string? oldKey = OwnKeyOf(settings);
            if (string.Equals(newKey, oldKey, StringComparison.Ordinal)) return null;
            string before = Own(settings);
            return new TeamSettingChange(Label, before.Length == 0 ? "not set" : before, after);
        }
    }

    /// <summary>Gives the defaults to compare against; no shared setting is a credential.</summary>
    private sealed class NoCredentials : ICredentialStore
    {
        public string? Get(string targetName) => null;
        public bool Set(string targetName, string secret, string? userName = null) => false;
        public bool Delete(string targetName) => false;
    }

    [JsonSerializable(typeof(TeamSettings))]
    [JsonSourceGenerationOptions(
        WriteIndented = true,
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UseStringEnumConverter = true)]
    private sealed partial class TeamSettingsJsonContext : JsonSerializerContext;
}
