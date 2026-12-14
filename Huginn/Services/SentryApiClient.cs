using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>
/// Talks to the Sentry REST API on behalf of one organization.
/// </summary>
/// <remarks>
/// The base URL is region-specific: an EU-resident organization answers on de.sentry.io and returns
/// nothing useful from sentry.io, so it comes from settings rather than being hardcoded.
/// </remarks>
public sealed class SentryApiClient : IDisposable
{
    private readonly HttpClient _http = new();
    private readonly string _baseUrl;

    public event Action<string>? AuthFailed;

    public SentryApiClient(string apiBaseUrl, string token)
    {
        _baseUrl = apiBaseUrl.TrimEnd('/');
        Log.Info($"SentryApiClient created: baseUrl={_baseUrl}");
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>
    /// Resolves the organization's display name, which doubles as an authentication check.
    /// Returns an empty string when the token is rejected, having raised <see cref="AuthFailed"/>.
    /// </summary>
    public async Task<string> GetOrganizationNameAsync(string organizationSlug, CancellationToken ct = default)
    {
        string url = $"{_baseUrl}/organizations/{Uri.EscapeDataString(organizationSlug)}/";
        Log.Info($"GET {url}");
        HttpResponseMessage resp = await _http.GetTimedAsync(url, ct);
        Log.Info($"  → {(int)resp.StatusCode} {resp.ReasonPhrase}");

        if (!resp.IsSuccessStatusCode)
        {
            string body = await resp.Content.ReadAsStringAsync(ct);
            Log.Error($"  Body: {body}");

            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                AuthFailed?.Invoke(resp.StatusCode.ToString());
                return "";
            }

            throw new HttpRequestException(
                $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Truncate(body, 200)}");
        }

        using JsonDocument doc = await JsonDocument.ParseAsync(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

        return doc.RootElement.TryGetProperty("name", out JsonElement name)
            ? name.GetString() ?? organizationSlug
            : organizationSlug;
    }

    /// <summary>Every project in the organization, for the settings picker.</summary>
    public async Task<List<string>> GetProjectSlugsAsync(
        string organizationSlug, CancellationToken ct = default)
    {
        List<string> slugs = [.. (await GetProjectsAsync(organizationSlug, ct)).Select(p => p.Slug)];
        slugs.Sort(StringComparer.OrdinalIgnoreCase);
        return slugs;
    }

    /// <summary>Every project in the organization as slug and id, every page of them.</summary>
    private async Task<List<(string Slug, string Id)>> GetProjectsAsync(string organizationSlug, CancellationToken ct)
    {
        string url = $"{_baseUrl}/organizations/{Uri.EscapeDataString(organizationSlug)}/projects/";
        List<(string Slug, string Id)> projects = [];

        string? cursor = null;
        for (int page = 0; page < MaxPages; page++)
        {
            string pageUrl = cursor is null ? url : $"{url}?cursor={Uri.EscapeDataString(cursor)}";
            (JsonDocument doc, string? link) = await GetPageAsync(pageUrl, ct);
            using (doc)
            {
                foreach (JsonElement project in doc.RootElement.EnumerateArray())
                {
                    string slug = Text(project, "slug");
                    if (slug.Length > 0) projects.Add((slug, Text(project, "id")));
                }
            }

            cursor = NextCursor(link);
            if (cursor is null) break;
        }

        return projects;
    }

    /// <summary>The numeric ids of the named projects, which the events and sessions endpoints filter by.</summary>
    public async Task<List<string>> GetProjectIdsAsync(
        string organizationSlug, IReadOnlyCollection<string> projectSlugs, CancellationToken ct = default)
    {
        HashSet<string> wanted = new(projectSlugs, StringComparer.OrdinalIgnoreCase);
        return [.. (await GetProjectsAsync(organizationSlug, ct))
            .Where(p => wanted.Contains(p.Slug) && p.Id.Length > 0)
            .Select(p => p.Id)];
    }

    private static string ProjectFilter(IReadOnlyCollection<string> projectIds) =>
        string.Concat(projectIds.Select(id => $"&project={Uri.EscapeDataString(id)}"));

    /// <summary>Issues per page, the most Sentry hands out at once.</summary>
    private const int PageSize = 100;

    /// <summary>
    /// Ceiling on pages read per poll. Each is its own request, and an organization with more than
    /// this many unresolved issues in the window is told so rather than shown a silently cut list.
    /// </summary>
    private const int MaxPages = 10;

    /// <summary>
    /// Unresolved issues seen within <see cref="SentryIssueItem.RecentWindow"/>, every page of
    /// them up to <see cref="MaxPages"/>.
    /// </summary>
    /// <param name="projectSlugs">
    /// The projects to report on. Empty returns nothing: watching everything by default would
    /// make the noisiest setting the one you get without choosing.
    /// </param>
    /// <returns>
    /// The issues, and whether that is all of them. Pages are asked for by reach in the window,
    /// so a list cut at the ceiling loses the issues that reached fewest people lately.
    /// </returns>
    public async Task<(List<SentryIssueItem> Issues, bool IsComplete)> GetIssuesAsync(
        string organizationSlug,
        IReadOnlyCollection<string> projectSlugs,
        CancellationToken ct = default)
    {
        List<SentryIssueItem> issues = [];
        if (projectSlugs.Count == 0) return (issues, true);

        // statsPeriod is the date filter. It scopes which issues come back and the top-level
        // counts, while lifetime carries the totals Sentry itself shows. groupStatsPeriod is the
        // sparkline alone.
        string url = $"{_baseUrl}/organizations/{Uri.EscapeDataString(organizationSlug)}/issues/"
                   + $"?query={Uri.EscapeDataString("is:unresolved")}"
                   + $"&statsPeriod={SentryIssueItem.RecentWindow}"
                   + $"&groupStatsPeriod={SeriesPeriod}"
                   + $"&limit={PageSize}&sort=user";

        string? cursor = null;
        for (int page = 0; page < MaxPages; page++)
        {
            string pageUrl = cursor is null ? url : $"{url}&cursor={Uri.EscapeDataString(cursor)}";
            (JsonDocument doc, string? link) = await GetPageAsync(pageUrl, ct);
            using (doc) issues.AddRange(ParseIssues(doc.RootElement, projectSlugs));

            cursor = NextCursor(link);
            if (cursor is null) return (issues, true);
        }

        return (issues, false);
    }

    /// <summary>The sparkline window, read back from the response under the same key.</summary>
    private const string SeriesPeriod = "24h";

    /// <summary>One page of the issue list, keeping the watched projects.</summary>
    /// <remarks>
    /// Filtering here rather than in the query keeps one listing for any number of projects. Reach
    /// and first seen come from lifetime: the top level is cut to the queried window, so read
    /// alone it calls a crash from April new and counts only its last fortnight.
    /// </remarks>
    public static List<SentryIssueItem> ParseIssues(JsonElement page, IReadOnlyCollection<string> projectSlugs)
    {
        HashSet<string> wanted = new(projectSlugs, StringComparer.OrdinalIgnoreCase);
        List<SentryIssueItem> issues = [];
        if (wanted.Count == 0) return issues;

        foreach (JsonElement issue in page.EnumerateArray())
        {
            string project = issue.TryGetProperty("project", out JsonElement p)
                             && p.TryGetProperty("slug", out JsonElement ps)
                ? ps.GetString() ?? "" : "";

            if (!wanted.Contains(project)) continue;

            JsonElement lifetime = issue.TryGetProperty("lifetime", out JsonElement l)
                                   && l.ValueKind == JsonValueKind.Object
                ? l : issue;

            issues.Add(new SentryIssueItem
            {
                Id = Text(issue, "id"),
                ShortId = Text(issue, "shortId"),
                Title = Text(issue, "title"),
                Culprit = Text(issue, "culprit"),
                Level = Text(issue, "level"),
                ProjectSlug = project,
                EventCount = Events(lifetime),
                UserCount = Users(lifetime),
                RecentEventCount = Events(issue),
                RecentUserCount = Users(issue),
                FirstSeen = Time(lifetime, "firstSeen"),
                LastSeen = Time(lifetime, "lastSeen"),
                Permalink = Text(issue, "permalink"),
                IsRegression = string.Equals(Text(issue, "substatus"), "regressed", StringComparison.OrdinalIgnoreCase),
                EventSeries = Series(issue, SeriesPeriod, out int bucketMinutes),
                SeriesBucketMinutes = bucketMinutes,
                AssigneeId = Assignee(issue, "id"),
                AssigneeName = Assignee(issue, "name"),
                AssigneeIsTeam = Assignee(issue, "type") == "team",
            });
        }

        return issues;
    }

    /// <summary>One field of assignedTo, which is null when nobody has the issue.</summary>
    private static string Assignee(JsonElement issue, string property) =>
        issue.TryGetProperty("assignedTo", out JsonElement to) && to.ValueKind == JsonValueKind.Object
            ? Text(to, property)
            : "";

    /// <summary>count comes back as a string, not a number.</summary>
    private static int Events(JsonElement counts) =>
        int.TryParse(Text(counts, "count"), out int c) ? c : 0;

    private static int Users(JsonElement counts) =>
        counts.TryGetProperty("userCount", out JsonElement u) && u.ValueKind == JsonValueKind.Number
        && u.TryGetInt32(out int uc) ? uc : 0;

    /// <summary>
    /// The cursor of the next page, from a Link header. Sentry always sends a next link, and says
    /// whether anything is behind it in its results attribute.
    /// </summary>
    public static string? NextCursor(string? link)
    {
        if (string.IsNullOrEmpty(link)) return null;

        foreach (string part in link.Split(','))
        {
            if (!part.Contains("rel=\"next\"", StringComparison.Ordinal)) continue;
            if (!part.Contains("results=\"true\"", StringComparison.Ordinal)) return null;

            const string marker = "cursor=\"";
            int start = part.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return null;
            start += marker.Length;
            int end = part.IndexOf('"', start);
            return end < 0 ? null : part[start..end];
        }

        return null;
    }

    /// <summary>
    /// Event counts per bucket, which the list response already carries under the stats period
    /// that was asked for. No extra request, so every issue gets one.
    /// </summary>
    /// <param name="bucketMinutes">
    /// Taken from the gap between the first two timestamps rather than assumed, so it stays right
    /// if the stats period changes.
    /// </param>
    private static IReadOnlyList<double> Series(JsonElement issue, string statsPeriod, out int bucketMinutes)
    {
        bucketMinutes = 0;

        if (!issue.TryGetProperty("stats", out JsonElement stats)
            || !stats.TryGetProperty(statsPeriod, out JsonElement points)
            || points.ValueKind != JsonValueKind.Array)
            return [];

        List<double> counts = [];
        long firstAt = 0, secondAt = 0;

        foreach (JsonElement point in points.EnumerateArray())
        {
            // Each point is [unixSeconds, count].
            if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() < 2) continue;

            long at = point[0].ValueKind == JsonValueKind.Number && point[0].TryGetInt64(out long seconds) ? seconds : 0;
            if (counts.Count == 0) firstAt = at;
            else if (counts.Count == 1) secondAt = at;

            counts.Add(point[1].ValueKind == JsonValueKind.Number && point[1].TryGetDouble(out double count) ? count : 0);
        }

        if (secondAt > firstAt) bucketMinutes = (int)((secondAt - firstAt) / 60);

        return counts;
    }

    /// <summary>The window the release lens looks for releases in.</summary>
    public const string ReleaseWindow = "7d";

    /// <summary>
    /// People with any error event per project, release and operating system over
    /// <see cref="ReleaseWindow"/>, for working out which release each platform is on now.
    /// </summary>
    /// <remarks>
    /// The errors dataset rather than sessions, because it is the one that carries the operating
    /// system, so one query separates the platforms without knowing how any app numbers its
    /// builds. Every page is read up to the usual ceiling: the newest release has the fewest
    /// people, so it is the one a cut by reach would lose, and a cut is logged.
    /// </remarks>
    public async Task<List<ReleaseRow>> GetReleaseRowsAsync(
        string organizationSlug, IReadOnlyCollection<string> projectSlugs, IReadOnlyCollection<string> projectIds,
        string environment, CancellationToken ct = default)
    {
        if (projectSlugs.Count == 0 || projectIds.Count == 0) return [];

        string env = environment.Length == 0 ? "" : $"&environment={Uri.EscapeDataString(environment)}";
        string url = $"{_baseUrl}/organizations/{Uri.EscapeDataString(organizationSlug)}/events/"
                   + $"?dataset=errors{ProjectFilter(projectIds)}{env}"
                   + "&field=project&field=release&field=os.name&field=count_unique(user)"
                   + $"&query={Uri.EscapeDataString("has:release has:os.name")}"
                   + $"&statsPeriod={ReleaseWindow}&sort=-count_unique(user)&per_page=100";

        List<ReleaseRow> rows = [];
        string? cursor = null;
        for (int page = 0; page < MaxPages; page++)
        {
            string pageUrl = cursor is null ? url : $"{url}&cursor={Uri.EscapeDataString(cursor)}";
            (JsonDocument doc, string? link) = await GetPageAsync(pageUrl, ct);
            using (doc) rows.AddRange(ParseReleaseRows(doc.RootElement, projectSlugs));

            cursor = NextCursor(link);
            if (cursor is null) return rows;
        }

        Log.Error($"Sentry's release rows were cut at {MaxPages} pages; the newest releases, which have the fewest people, may be missing");
        return rows;
    }

    public static List<ReleaseRow> ParseReleaseRows(JsonElement response, IReadOnlyCollection<string> projectSlugs)
    {
        HashSet<string> wanted = new(projectSlugs, StringComparer.OrdinalIgnoreCase);
        List<ReleaseRow> rows = [];

        if (!response.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            return rows;

        foreach (JsonElement row in data.EnumerateArray())
        {
            string project = Text(row, "project");
            string release = Text(row, "release");
            string platform = Text(row, "os.name");
            if (!wanted.Contains(project) || release.Length == 0 || platform.Length == 0) continue;

            int users = row.TryGetProperty("count_unique(user)", out JsonElement u)
                        && u.ValueKind == JsonValueKind.Number && u.TryGetInt32(out int n) ? n : 0;
            rows.Add(new ReleaseRow(project, release, platform, users));
        }

        return rows;
    }

    /// <summary>
    /// Distinct people with a session in the watched projects over a span, in total and per day.
    /// </summary>
    /// <param name="period">Sentry's period notation, e.g. "30d".</param>
    /// <param name="interval">
    /// The bucket. Sentry rounds the period out to whole buckets, so a total over 24 hours asks
    /// for hours, or it would count from the start of yesterday; a daily series asks for days.
    /// </param>
    public async Task<ActiveUsersSeries> GetActiveUsersAsync(
        string organizationSlug, IReadOnlyCollection<string> projectIds, string period, string interval,
        CancellationToken ct = default)
    {
        string url = $"{_baseUrl}/organizations/{Uri.EscapeDataString(organizationSlug)}/sessions/"
                   + $"?field=count_unique(user)&field=crash_free_rate(user)&groupBy=project{ProjectFilter(projectIds)}"
                   + $"&statsPeriod={period}&interval={interval}";

        using JsonDocument doc = await GetAsync(url, ct);
        return ParseActiveUsers(doc.RootElement);
    }

    /// <summary>
    /// The sessions answer summed over projects, which are separate apps, so their people add
    /// up. The last daily bucket is the day in progress and is left out of the series.
    /// </summary>
    public static ActiveUsersSeries ParseActiveUsers(JsonElement response)
    {
        int total = 0;
        List<int> daily = [];
        List<double> crashFreeWeighted = [];

        if (response.TryGetProperty("groups", out JsonElement groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement group in groups.EnumerateArray())
            {
                if (group.TryGetProperty("totals", out JsonElement totals)
                    && totals.TryGetProperty("count_unique(user)", out JsonElement t)
                    && t.ValueKind == JsonValueKind.Number)
                    total += t.GetInt32();

                if (!group.TryGetProperty("series", out JsonElement series)
                    || !series.TryGetProperty("count_unique(user)", out JsonElement points)
                    || points.ValueKind != JsonValueKind.Array)
                    continue;

                JsonElement? rates = series.TryGetProperty("crash_free_rate(user)", out JsonElement r)
                                     && r.ValueKind == JsonValueKind.Array ? r : null;

                int i = 0;
                foreach (JsonElement point in points.EnumerateArray())
                {
                    int n = point.ValueKind == JsonValueKind.Number ? point.GetInt32() : 0;
                    if (i < daily.Count) daily[i] += n; else daily.Add(n);

                    // Weighted by the day's people, so a busy app's rate counts for more than a quiet one's.
                    double rate = rates is { } list && i < list.GetArrayLength() && list[i].ValueKind == JsonValueKind.Number
                        ? list[i].GetDouble() : double.NaN;
                    double weighted = double.IsNaN(rate) ? 0 : rate * n;
                    if (i < crashFreeWeighted.Count) crashFreeWeighted[i] += weighted; else crashFreeWeighted.Add(weighted);
                    i++;
                }
            }
        }

        if (daily.Count > 0) daily.RemoveAt(daily.Count - 1);
        List<double?> crashFree = [.. daily.Select((n, i) => n > 0 && i < crashFreeWeighted.Count ? crashFreeWeighted[i] / n : (double?)null)];

        DateOnly first = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-daily.Count);
        if (response.TryGetProperty("intervals", out JsonElement intervals) && intervals.ValueKind == JsonValueKind.Array
            && intervals.GetArrayLength() > 0 && intervals[0].TryGetDateTimeOffset(out DateTimeOffset start))
            first = DateOnly.FromDateTime(start.UtcDateTime);

        return new ActiveUsersSeries(total, daily, first, crashFree);
    }

    /// <summary>When a release was made in Sentry, or null when it does not say.</summary>
    public async Task<DateTimeOffset?> GetReleaseCreatedAsync(
        string organizationSlug, string release, CancellationToken ct = default)
    {
        using JsonDocument doc = await GetAsync(
            $"{_baseUrl}/organizations/{Uri.EscapeDataString(organizationSlug)}"
            + $"/releases/{Uri.EscapeDataString(release)}/", ct);

        DateTimeOffset at = Time(doc.RootElement, "dateCreated");
        return at == DateTimeOffset.MinValue ? null : at;
    }

    /// <summary>
    /// Crash-free users and people on each named release over the last day, from sessions, keyed
    /// by release name. A release missing from the answer had no sessions.
    /// </summary>
    /// <remarks>An hourly interval, so the day is the last 24 hours rather than rounded out to whole days.</remarks>
    public async Task<Dictionary<string, ReleaseHealth>> GetReleaseHealthAsync(
        string organizationSlug, IReadOnlyCollection<string> releases, IReadOnlyCollection<string> projectIds,
        CancellationToken ct = default)
    {
        if (releases.Count == 0 || projectIds.Count == 0) return [];

        string list = string.Join(",", releases.Select(r => $"\"{r.Replace("\"", "\\\"")}\""));
        string url = $"{_baseUrl}/organizations/{Uri.EscapeDataString(organizationSlug)}/sessions/"
                   + $"?field=crash_free_rate(user)&field=count_unique(user)&groupBy=release{ProjectFilter(projectIds)}"
                   + $"&query={Uri.EscapeDataString($"release:[{list}]")}&statsPeriod=24h&interval=1h";

        using JsonDocument doc = await GetAsync(url, ct);
        return ParseReleaseHealth(doc.RootElement);
    }

    /// <summary>Crash-free users and people on one release between two moments, from sessions. Null without any.</summary>
    public async Task<ReleaseHealth?> GetReleaseHealthBetweenAsync(
        string organizationSlug, string release, DateTimeOffset start, DateTimeOffset end,
        IReadOnlyCollection<string> projectIds, CancellationToken ct = default)
    {
        // Hourly, so the span is not rounded out to whole days. Fourteen days of hours is 336
        // buckets, inside what Sentry allows, and only the totals are read.
        const string interval = "1h";
        string url = $"{_baseUrl}/organizations/{Uri.EscapeDataString(organizationSlug)}/sessions/"
                   + $"?field=crash_free_rate(user)&field=count_unique(user)&groupBy=release{ProjectFilter(projectIds)}"
                   + $"&query={Uri.EscapeDataString($"release:\"{release.Replace("\"", "\\\"")}\"")}"
                   + $"&start={Uri.EscapeDataString(start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture))}"
                   + $"&end={Uri.EscapeDataString(end.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture))}"
                   + $"&interval={interval}";

        using JsonDocument doc = await GetAsync(url, ct);
        return ParseReleaseHealth(doc.RootElement).GetValueOrDefault(release);
    }

    public static Dictionary<string, ReleaseHealth> ParseReleaseHealth(JsonElement response)
    {
        Dictionary<string, ReleaseHealth> health = [];
        if (!response.TryGetProperty("groups", out JsonElement groups) || groups.ValueKind != JsonValueKind.Array)
            return health;

        foreach (JsonElement group in groups.EnumerateArray())
        {
            string release = group.TryGetProperty("by", out JsonElement by) ? Text(by, "release") : "";
            if (release.Length == 0 || !group.TryGetProperty("totals", out JsonElement totals)) continue;

            double? rate = totals.TryGetProperty("crash_free_rate(user)", out JsonElement r)
                           && r.ValueKind == JsonValueKind.Number && r.TryGetDouble(out double value)
                ? value : null;
            int users = totals.TryGetProperty("count_unique(user)", out JsonElement u)
                        && u.ValueKind == JsonValueKind.Number && u.TryGetInt32(out int n) ? n : 0;

            health[release] = new ReleaseHealth(users > 0 ? rate : null, users);
        }

        return health;
    }

    /// <summary>
    /// People each unresolved issue has reached on one release and platform within a window,
    /// keyed by issue id, every page of them: an issue missing from the answer is called absent
    /// from the release, so a cut list would call the least reaching ones old.
    /// </summary>
    /// <remarks>
    /// The platform is part of the search because two platforms can ship under the same release
    /// name, and their people must not be counted on both.
    /// </remarks>
    public async Task<Dictionary<string, int>> GetIssueUsersOnReleaseAsync(
        string organizationSlug, IReadOnlyCollection<string> projectSlugs, string release, string platform,
        string period, CancellationToken ct = default)
    {
        string query = $"is:unresolved release:{Quoted(release)} os.name:{Quoted(platform)}";
        string url = $"{_baseUrl}/organizations/{Uri.EscapeDataString(organizationSlug)}/issues/"
                   + $"?query={Uri.EscapeDataString(query)}"
                   + $"&statsPeriod={period}&limit={PageSize}&sort=user";

        Dictionary<string, int> users = [];
        string? cursor = null;
        for (int page = 0; page < MaxPages; page++)
        {
            string pageUrl = cursor is null ? url : $"{url}&cursor={Uri.EscapeDataString(cursor)}";
            (JsonDocument doc, string? link) = await GetPageAsync(pageUrl, ct);
            using (doc)
            {
                foreach ((string id, int n) in ParseFilteredUsers(doc.RootElement, projectSlugs)) users[id] = n;
            }

            cursor = NextCursor(link);
            if (cursor is null) return users;
        }

        // Cut short, so absence means nothing: the caller leaves the release unread.
        throw new HttpRequestException($"More than {MaxPages * PageSize} issues on {release} ({platform}); not judging it");
    }

    private static string Quoted(string value) => $"\"{value.Replace("\"", "\\\"")}\"";

    /// <summary>
    /// People per issue under the search, keyed by issue id. The top-level counts are scoped by
    /// time alone; what the search's event filters (a release, a platform) narrowed them to is
    /// under filtered, so that is read wherever Sentry sends it.
    /// </summary>
    public static Dictionary<string, int> ParseFilteredUsers(JsonElement page, IReadOnlyCollection<string> projectSlugs)
    {
        HashSet<string> wanted = new(projectSlugs, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> users = [];

        foreach (JsonElement issue in page.EnumerateArray())
        {
            string project = issue.TryGetProperty("project", out JsonElement p) ? Text(p, "slug") : "";
            if (!wanted.Contains(project)) continue;

            JsonElement counts = issue.TryGetProperty("filtered", out JsonElement f) && f.ValueKind == JsonValueKind.Object
                ? f : issue;
            users[Text(issue, "id")] = Users(counts);
        }

        return users;
    }

    /// <summary>
    /// First and last app version an issue has been seen in. These are only on the issue detail
    /// endpoint, so this is a second request per issue and the caller should cache it.
    /// </summary>
    /// <remarks>
    /// The path must be organization scoped. The bare /issues/{id}/ form is legacy and answers 404
    /// on a region host.
    /// </remarks>
    public async Task<(string First, string Last, WorkReference Reference)> GetIssueReleasesAsync(
        string organizationSlug, string issueId, CancellationToken ct = default)
    {
        using JsonDocument doc = await GetAsync(
            $"{_baseUrl}/organizations/{Uri.EscapeDataString(organizationSlug)}"
            + $"/issues/{Uri.EscapeDataString(issueId)}/", ct);

        return (Version(doc.RootElement, "firstRelease"), Version(doc.RootElement, "lastRelease"),
            ParseWorkReference(doc.RootElement));
    }

    /// <summary>
    /// The pull request and work item the newest notes on an issue name, in Azure DevOps'
    /// mention syntax. The detail response carries the notes in its activity, newest first, so
    /// this costs no request of its own. Each is taken from the newest note that names one.
    /// A line starting "Blocked:" says the fix waits on what follows, and the newest note with
    /// such a line or one starting "Unblocked" decides whether it still does. A reference inside
    /// the reason names what it waits on, not the fix.
    /// </summary>
    public static WorkReference ParseWorkReference(JsonElement detail)
    {
        if (!detail.TryGetProperty("activity", out JsonElement activity) || activity.ValueKind != JsonValueKind.Array)
            return WorkReference.None;

        int? pr = null, item = null;
        string? blocked = null;
        bool blockDecided = false;
        foreach (JsonElement entry in activity.EnumerateArray())
        {
            if (Text(entry, "type") != "note" || !entry.TryGetProperty("data", out JsonElement data)) continue;

            List<string> rest = [];
            foreach (string raw in Text(data, "text").Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("blocked:", StringComparison.OrdinalIgnoreCase))
                {
                    if (!blockDecided) blocked = line["blocked:".Length..].Trim();
                    blockDecided = true;
                }
                else
                {
                    if (line.StartsWith("unblocked", StringComparison.OrdinalIgnoreCase)) blockDecided = true;
                    rest.Add(line);
                }
            }

            string text = string.Join("\n", rest);
            pr ??= Mention(text, '!');
            item ??= Mention(text, '#');
            if (pr is not null && item is not null && blockDecided) break;
        }

        return pr is null && item is null && blocked is null ? WorkReference.None : new WorkReference(pr, item, blocked);
    }

    /// <summary>The first number written straight after the marker, e.g. 4321 in "PR !4321.".</summary>
    private static int? Mention(string text, char marker)
    {
        System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(
            text, $@"(?<![\w{marker}]){System.Text.RegularExpressions.Regex.Escape(marker.ToString())}(\d+)(?!\w)");
        return m.Success && int.TryParse(m.Groups[1].Value, out int id) ? id : null;
    }

    /// <summary>
    /// The version a human would recognize: no package prefix, no build ordinal.
    /// </summary>
    /// <remarks>
    /// Mobile releases arrive as "package@1.2.3+456". The package repeats the project and the
    /// ordinal after "+" is build metadata, so neither helps decide whether a fix has shipped.
    /// </remarks>
    private static string Version(JsonElement issue, string property)
    {
        if (!issue.TryGetProperty(property, out JsonElement release)
            || release.ValueKind != JsonValueKind.Object)
            return "";

        string shortVersion = Text(release, "shortVersion");
        string version = shortVersion.Length > 0 ? shortVersion : Text(release, "version");

        int at = version.LastIndexOf('@');
        if (at >= 0) version = version[(at + 1)..];

        int plus = version.IndexOf('+');
        if (plus >= 0) version = version[..plus];

        return version;
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement e) && e.ValueKind == JsonValueKind.String
            ? e.GetString() ?? "" : "";

    private static DateTimeOffset Time(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement e)
        && DateTimeOffset.TryParse(e.GetString(), out DateTimeOffset value)
            ? value : DateTimeOffset.MinValue;

    private async Task<JsonDocument> GetAsync(string url, CancellationToken ct) =>
        (await GetPageAsync(url, ct)).Doc;

    /// <summary>A response with the Link header that says where the next page is.</summary>
    private async Task<(JsonDocument Doc, string? Link)> GetPageAsync(string url, CancellationToken ct)
    {
        Log.Info($"GET {url}");
        HttpResponseMessage resp = await _http.GetTimedAsync(url, ct);
        Log.Info($"  → {(int)resp.StatusCode} {resp.ReasonPhrase}");

        if (!resp.IsSuccessStatusCode)
        {
            string body = await resp.Content.ReadAsStringAsync(ct);
            Log.Error($"  Body: {Truncate(body, 400)}");

            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                AuthFailed?.Invoke(resp.StatusCode.ToString());

            throw new HttpRequestException(
                $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Truncate(body, 200)}");
        }

        string? link = resp.Headers.TryGetValues("Link", out IEnumerable<string>? values)
            ? string.Join(",", values) : null;

        return (await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct), link);
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    public void Dispose() => _http.Dispose();
}
