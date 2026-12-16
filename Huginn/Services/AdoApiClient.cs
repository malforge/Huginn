using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Huginn.Models;

namespace Huginn.Services;

public sealed class AdoApiClient : IDisposable
{
    private readonly HttpClient _http = new();
    private readonly string _baseUrl;
    private readonly string _org;
    private readonly string _project;
    private string _projectId = "";

    public event Action<string>? AuthFailed;

    public AdoApiClient(string organization, string project, string pat)
    {
        _org = organization;
        _project = project;
        _baseUrl = $"https://dev.azure.com/{Uri.EscapeDataString(organization)}/{Uri.EscapeDataString(project)}";
        Log.Info($"AdoApiClient created: org={organization}, project={project}, baseUrl={_baseUrl}");
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($":{pat}")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<string> GetMyProfileIdAsync(CancellationToken ct = default)
    {
        // connectiondata is preview-only at all API versions; this is permanent, not actually "beta"
        var url = $"https://dev.azure.com/{Uri.EscapeDataString(_org)}/_apis/connectiondata?api-version=7.0-preview";
        Log.Info($"GET {url}");
        var resp = await _http.GetTimedAsync(url, ct);
        Log.Info($"  → {(int)resp.StatusCode} {resp.ReasonPhrase}");

        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            Log.Error($"  Body: {body}");

            if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized
                or System.Net.HttpStatusCode.Forbidden)
            {
                AuthFailed?.Invoke(resp.StatusCode.ToString());
                return "";
            }

            throw new HttpRequestException(
                $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Truncate(body, 200)}");
        }

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var id = doc.RootElement.GetProperty("authenticatedUser").GetProperty("id").GetString() ?? "";
        Log.Info($"  Identity ID: {id}");
        return id;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    public async Task<List<PullRequestItem>> GetPullRequestsByReviewerAsync(string reviewerId, CancellationToken ct = default)
    {
        var url = $"{_baseUrl}/_apis/git/pullrequests?searchCriteria.reviewerId={Uri.EscapeDataString(reviewerId)}&searchCriteria.status=active&api-version=7.0";
        return await FetchPullRequests(url, ct);
    }

    public async Task<List<PullRequestItem>> GetPullRequestsByCreatorAsync(string creatorId, CancellationToken ct = default)
    {
        var url = $"{_baseUrl}/_apis/git/pullrequests?searchCriteria.creatorId={Uri.EscapeDataString(creatorId)}&searchCriteria.status=active&api-version=7.0";
        return await FetchPullRequests(url, ct);
    }

    private async Task<List<PullRequestItem>> FetchPullRequests(string url, CancellationToken ct)
    {
        var result = new List<PullRequestItem>();
        try
        {
            Log.Info($"GET {url}");
            var resp = await _http.GetTimedAsync(url, ct);
            Log.Info($"  → {(int)resp.StatusCode} {resp.ReasonPhrase}");

            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                Log.Error($"  Body: {body}");

                if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized
                    or System.Net.HttpStatusCode.Forbidden)
                {
                    AuthFailed?.Invoke(resp.StatusCode.ToString());
                    return result;
                }

                return result;
            }
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var count = doc.RootElement.GetProperty("count").GetInt32();
            Log.Info($"  PR count: {count}");

            foreach (var pr in doc.RootElement.GetProperty("value").EnumerateArray())
            {
                var reviewers = new List<ReviewerInfo>();
                if (pr.TryGetProperty("reviewers", out var revArr))
                {
                    foreach (var r in revArr.EnumerateArray())
                    {
                        reviewers.Add(new ReviewerInfo
                        {
                            Id = r.TryGetProperty("id", out var rid) ? rid.GetString() ?? "" : "",
                            DisplayName = r.GetProperty("displayName").GetString() ?? "",
                            UniqueName = r.GetProperty("uniqueName").GetString() ?? "",
                            Vote = r.GetProperty("vote").GetInt32(),
                        });
                    }
                }

                var createdBy = pr.GetProperty("createdBy");
                var repo = pr.GetProperty("repository");
                var autoCompleteSet = pr.TryGetProperty("autoCompleteSetBy", out var ac)
                                      && ac.ValueKind == JsonValueKind.Object;
                var isDraft = pr.TryGetProperty("isDraft", out var draft) && draft.GetBoolean();
                var head = pr.TryGetProperty("lastMergeSourceCommit", out var source)
                           && source.ValueKind == JsonValueKind.Object
                           && source.TryGetProperty("commitId", out var commit)
                    ? commit.GetString() ?? ""
                    : "";
                var mergeStatus = pr.TryGetProperty("mergeStatus", out var merge) && merge.ValueKind == JsonValueKind.String
                    ? merge.GetString() ?? ""
                    : "";

                result.Add(new PullRequestItem
                {
                    PullRequestId = pr.GetProperty("pullRequestId").GetInt32(),
                    Title = pr.GetProperty("title").GetString() ?? "",
                    Status = pr.GetProperty("status").GetString() ?? "",
                    CreatedByName = createdBy.GetProperty("displayName").GetString() ?? "",
                    RepositoryName = repo.GetProperty("name").GetString() ?? "",
                    RepositoryId = repo.GetProperty("id").GetString() ?? "",
                    CreationDate = pr.GetProperty("creationDate").GetDateTime(),
                    Reviewers = reviewers,
                    IsAutoCompleteSet = autoCompleteSet,
                    IsDraft = isDraft,
                    HeadCommit = head,
                    MergeStatus = mergeStatus,
                });
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"FetchPullRequests exception: {ex}");
        }

        return result;
    }

    public async Task EnrichWithPipelineStatusAsync(List<PullRequestItem> prs, CancellationToken ct = default)
    {
        // We need the project ID (GUID) for policy evaluations: fetch once
        if (string.IsNullOrEmpty(_projectId))
        {
            var projUrl = $"https://dev.azure.com/{Uri.EscapeDataString(_org)}/_apis/projects/{Uri.EscapeDataString(_project)}?api-version=7.0";
            Log.Info($"GET {projUrl}");
            var projResp = await _http.GetTimedAsync(projUrl, ct);
            Log.Info($"  → {(int)projResp.StatusCode} {projResp.ReasonPhrase}");
            if (!projResp.IsSuccessStatusCode) return;
            using var projDoc = await JsonDocument.ParseAsync(await projResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            _projectId = projDoc.RootElement.GetProperty("id").GetString() ?? "";
            Log.Info($"  Project ID: {_projectId}");
        }

        var tasks = prs.Select(pr => FetchPolicyEvaluationsAsync(pr, ct));
        await Task.WhenAll(tasks);
    }

    private async Task FetchPolicyEvaluationsAsync(PullRequestItem pr, CancellationToken ct)
    {
        try
        {
            var artifactId = $"vstfs:///CodeReview/CodeReviewId/{_projectId}/{pr.PullRequestId}";
            var url = $"{_baseUrl}/_apis/policy/evaluations?artifactId={artifactId}&api-version=7.0-preview";
            Log.Info($"GET {url}");
            var resp = await _http.GetTimedAsync(url, ct);
            Log.Info($"  → {(int)resp.StatusCode} {resp.ReasonPhrase}");

            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                Log.Error($"  Body: {body}");
                return;
            }

            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

            (pr.Checks, pr.PipelineStatus, pr.Policies) = PolicyGates.Read(doc.RootElement);
            pr.PoliciesRead = true;
            foreach (var check in pr.Checks) Log.Info($"    Policy: {check.Name} = {check.State}");

            Log.Info($"  PR !{pr.PullRequestId} pipeline: {pr.PipelineStatus} ({pr.Checks.Count} build checks)");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"FetchPolicyEvals PR !{pr.PullRequestId}: {ex.Message}");
        }
    }

    /// <summary>The kinds of policy the project's branches enforce, which a team may let a ready pull request still wait on.</summary>
    public async Task<List<string>> GetBranchPolicyTypesAsync(CancellationToken ct = default)
    {
        try
        {
            using JsonDocument? doc = await GetJsonAsync($"{_baseUrl}/_apis/policy/configurations?api-version=7.0", ct);
            return doc is null ? [] : ParseBranchPolicyTypes(doc.RootElement);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"GetBranchPolicyTypes: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// The distinct type names of the enabled, blocking policies scoped to a branch, sorted. A
    /// policy scoped only to a repository, such as a file size limit, applies to pushes rather
    /// than to completing a pull request.
    /// </summary>
    public static List<string> ParseBranchPolicyTypes(JsonElement root) =>
    [
        .. root.GetProperty("value").EnumerateArray()
            .Where(c => c.TryGetProperty("isEnabled", out var e) && e.GetBoolean()
                        && c.TryGetProperty("isBlocking", out var b) && b.GetBoolean()
                        && c.TryGetProperty("settings", out var s) && s.TryGetProperty("scope", out var scope)
                        && scope.ValueKind == JsonValueKind.Array
                        && scope.EnumerateArray().Any(x => x.TryGetProperty("refName", out var r) && r.ValueKind == JsonValueKind.String))
            .Select(c => c.TryGetProperty("type", out var t) && t.TryGetProperty("displayName", out var n) ? n.GetString() ?? "" : "")
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase),
    ];

    // ── Build / Pipeline APIs ────────────────────────────────────────

    public async Task<List<PipelineDefinition>> GetBuildDefinitionsAsync(CancellationToken ct = default)
    {
        var result = new List<PipelineDefinition>();
        try
        {
            var url = $"{_baseUrl}/_apis/build/definitions?api-version=7.0";
            Log.Info($"GET {url}");
            var resp = await _http.GetTimedAsync(url, ct);
            Log.Info($"  → {(int)resp.StatusCode} {resp.ReasonPhrase}");
            if (!resp.IsSuccessStatusCode) return result;

            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            foreach (var def in doc.RootElement.GetProperty("value").EnumerateArray())
            {
                result.Add(new PipelineDefinition
                {
                    Id = def.GetProperty("id").GetInt32(),
                    Name = def.GetProperty("name").GetString() ?? "",
                    Path = def.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "",
                });
            }

            Log.Info($"  Definitions: {result.Count}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Error($"GetBuildDefinitions: {ex.Message}"); }
        return result;
    }

    public async Task<List<BuildItem>> GetMyRecentFailedBuildsAsync(string userId, DateTime since, CancellationToken ct = default)
    {
        var result = new List<BuildItem>();
        try
        {
            var minTime = since.ToString("O");
            var url = $"{_baseUrl}/_apis/build/builds?requestedFor={Uri.EscapeDataString(userId)}"
                      + $"&statusFilter=completed&resultFilter=failed"
                      + $"&minTime={Uri.EscapeDataString(minTime)}&api-version=7.0";
            Log.Info($"GET {url}");
            var resp = await _http.GetTimedAsync(url, ct);
            Log.Info($"  → {(int)resp.StatusCode} {resp.ReasonPhrase}");
            if (!resp.IsSuccessStatusCode) return result;

            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            result = ParseBuilds(doc);
            Log.Info($"  My failed builds since {minTime}: {result.Count}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Error($"GetMyRecentFailedBuilds: {ex.Message}"); }
        return result;
    }

    public async Task<List<BuildItem>> GetLatestBuildsForDefinitionsAsync(List<int> definitionIds, CancellationToken ct = default)
    {
        var result = new List<BuildItem>();
        if (definitionIds.Count == 0) return result;
        try
        {
            var ids = string.Join(",", definitionIds);
            var url = $"{_baseUrl}/_apis/build/builds?definitions={ids}"
                      + "&maxBuildsPerDefinition=1&statusFilter=completed&api-version=7.0";
            Log.Info($"GET {url}");
            var resp = await _http.GetTimedAsync(url, ct);
            Log.Info($"  → {(int)resp.StatusCode} {resp.ReasonPhrase}");
            if (!resp.IsSuccessStatusCode) return result;

            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            result = ParseBuilds(doc);
            Log.Info($"  Latest builds for {definitionIds.Count} definitions: {result.Count}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Error($"GetLatestBuildsForDefinitions: {ex.Message}"); }
        return result;
    }

    /// <summary>
    /// Gets every run of one pipeline on one branch queued since <paramref name="since"/>, in any
    /// state, including queued and running ones. Used to decide whether a failure has been fixed
    /// or is being retried.
    /// </summary>
    public async Task<List<BuildItem>> GetBuildRunsOnBranchSinceAsync(
        int definitionId, string branch, DateTime since, CancellationToken ct = default)
    {
        var result = new List<BuildItem>();
        try
        {
            // No statusFilter, so runs in every state come back. With queueTimeDescending,
            // minTime filters on queue time rather than finish time, so runs still under way count.
            var url = $"{_baseUrl}/_apis/build/builds?definitions={definitionId}"
                      + $"&branchName={Uri.EscapeDataString(branch)}"
                      + $"&minTime={Uri.EscapeDataString(since.ToUniversalTime().ToString("O"))}"
                      + "&queryOrder=queueTimeDescending&api-version=7.0";
            Log.Info($"GET {url}");
            var resp = await _http.GetTimedAsync(url, ct);
            Log.Info($"  → {(int)resp.StatusCode} {resp.ReasonPhrase}");
            if (!resp.IsSuccessStatusCode) return result;

            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            result = ParseBuilds(doc);
            Log.Info($"  Runs on {branch} since {since:O}: {result.Count}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Error($"GetBuildRunsOnBranchSince: {ex.Message}"); }
        return result;
    }

    private static List<BuildItem> ParseBuilds(JsonDocument doc)
    {
        var items = new List<BuildItem>();
        foreach (var b in doc.RootElement.GetProperty("value").EnumerateArray())
        {
            var resultStr = b.TryGetProperty("result", out var r) ? r.GetString() ?? "" : "";
            var buildResult = resultStr switch
            {
                "succeeded" => BuildResult.Succeeded,
                "partiallySucceeded" => BuildResult.PartiallySucceeded,
                "failed" => BuildResult.Failed,
                "canceled" => BuildResult.Canceled,
                _ => BuildResult.None,
            };

            var defName = "";
            var defId = 0;
            if (b.TryGetProperty("definition", out var def))
            {
                defName = def.TryGetProperty("name", out var dn) ? dn.GetString() ?? "" : "";
                defId = def.TryGetProperty("id", out var did) ? did.GetInt32() : 0;
            }

            var requestedBy = "";
            if (b.TryGetProperty("requestedFor", out var rf))
                requestedBy = rf.TryGetProperty("displayName", out var dn2) ? dn2.GetString() ?? "" : "";

            var webUrl = "";
            if (b.TryGetProperty("_links", out var links)
                && links.TryGetProperty("web", out var web)
                && web.TryGetProperty("href", out var href))
                webUrl = href.GetString() ?? "";

            items.Add(new BuildItem
            {
                Id = b.GetProperty("id").GetInt32(),
                DefinitionId = defId,
                DefinitionName = defName,
                Result = buildResult,
                SourceBranch = b.TryGetProperty("sourceBranch", out var sb) ? sb.GetString() ?? "" : "",
                Status = b.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "",
                RequestedBy = requestedBy,
                QueueTime = b.TryGetProperty("queueTime", out var qt) ? qt.GetDateTime() : DateTime.MinValue,
                FinishTime = b.TryGetProperty("finishTime", out var ft) ? ft.GetDateTime() : DateTime.MinValue,
                WebUrl = webUrl,
            });
        }
        return items;
    }

    /// <summary>
    /// A pull request by id alone, wherever it lives in the organization, with where its merge
    /// stands against <paramref name="releasedBranch"/>. Null when it cannot be read.
    /// </summary>
    /// <param name="releasedBranch">The branch releases ship from, without "refs/heads/". Empty skips that check.</param>
    public async Task<PullRequestFix?> GetPullRequestFixAsync(int id, string releasedBranch, CancellationToken ct = default)
    {
        using JsonDocument? pr = await GetJsonAsync(
            $"https://dev.azure.com/{Uri.EscapeDataString(_org)}/_apis/git/pullrequests/{id}?api-version=7.0", ct);
        if (pr is null) return null;

        JsonElement root = pr.RootElement;
        string status = root.TryGetProperty("status", out JsonElement st) ? st.GetString() ?? "" : "";
        string merge = root.TryGetProperty("lastMergeCommit", out JsonElement lm)
                       && lm.TryGetProperty("commitId", out JsonElement c) ? c.GetString() ?? "" : "";
        string repo = root.TryGetProperty("repository", out JsonElement r)
                      && r.TryGetProperty("id", out JsonElement rid) ? rid.GetString() ?? "" : "";

        bool? onBranch = null;
        if (status == "completed" && merge.Length > 0 && repo.Length > 0 && releasedBranch.Length > 0)
            onBranch = await IsOnBranchAsync(repo, merge, releasedBranch, ct);

        return new PullRequestFix(id, status, onBranch);
    }

    /// <summary>
    /// Whether a commit is in a branch's history: its merge base with the branch tip is itself.
    /// Null when either cannot be read.
    /// </summary>
    private async Task<bool?> IsOnBranchAsync(string repositoryId, string commit, string branch, CancellationToken ct)
    {
        string repo = $"https://dev.azure.com/{Uri.EscapeDataString(_org)}/_apis/git/repositories/{Uri.EscapeDataString(repositoryId)}";

        using JsonDocument? refs = await GetJsonAsync(
            $"{repo}/refs?filter={Uri.EscapeDataString($"heads/{branch}")}&api-version=7.0", ct);
        if (refs is null) return null;

        string tip = "";
        foreach (JsonElement entry in refs.RootElement.GetProperty("value").EnumerateArray())
        {
            // The filter is a prefix, so "release" also lists "release-candidate/...".
            if (entry.GetProperty("name").GetString() == $"refs/heads/{branch}")
                tip = entry.GetProperty("objectId").GetString() ?? "";
        }
        if (tip.Length == 0) return null;
        if (string.Equals(tip, commit, StringComparison.OrdinalIgnoreCase)) return true;

        using JsonDocument? bases = await GetJsonAsync(
            $"{repo}/commits/{Uri.EscapeDataString(commit)}/mergebases?otherCommitId={Uri.EscapeDataString(tip)}&api-version=7.1-preview.1", ct);
        if (bases is null) return null;

        return bases.RootElement.GetProperty("value").EnumerateArray()
            .Any(b => string.Equals(b.GetProperty("commitId").GetString(), commit, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The newest tag in a repository under any of the given prefixes, e.g. "deploy/", with
    /// when it was made. Newest by name, compared digit-aware, so both timestamped names and
    /// version numbers order correctly. Null when there is none; a request that fails throws, so
    /// the caller can tell "no deploy" from "could not look".
    /// </summary>
    /// <remarks>
    /// Tags under the first prefix mark whole deploys and those under the others partial ones.
    /// The deploy also carries every tag found, newest first, and the newest whole deploy with
    /// its date, so a service can be told to be behind a whole deploy rather than only off the
    /// newest tag, which a partial deploy that left it alone would make it.
    /// </remarks>
    public async Task<Deploy?> GetNewestTagAsync(string repository, IReadOnlyCollection<string> prefixes, CancellationToken ct = default)
    {
        string repo = $"{_baseUrl}/_apis/git/repositories/{Uri.EscapeDataString(repository)}";

        List<(string Prefix, JsonDocument Listing)> listings = [];
        List<TagRef> ordered;
        try
        {
            foreach (string prefix in prefixes)
            {
                // Peeled, so an annotated tag also names the commit it points at, and a lightweight
                // one (which names a commit itself) is told apart without a lookup that would answer 404.
                JsonDocument refs = await GetJsonAsync(
                    $"{repo}/refs?filter={Uri.EscapeDataString($"tags/{prefix}")}&peelTags=true&api-version=7.0", ct)
                    ?? throw new HttpRequestException($"Could not list the tags under {prefix} in {repository}");
                listings.Add((prefix, refs));
            }

            ordered = Arrange(listings.Select(l => (l.Prefix, l.Listing.RootElement)), prefixes);
        }
        finally
        {
            foreach ((_, JsonDocument listing) in listings) listing.Dispose();
        }

        if (ordered.Count == 0) return null;

        TagRef newest = ordered[0];
        DateTimeOffset at = await TagDateAsync(repo, newest.Name, newest.ObjectId, newest.Annotated, ct)
                            ?? throw new HttpRequestException($"Could not read when {newest.Name} was made");

        // A whole deploy whose date the server will not give leaves the comparison out rather
        // than the deploy. A request that fails outright fails the read, as for the newest tag.
        Deploy? whole = null;
        if (NewestWhole(ordered) is { } w)
        {
            DateTimeOffset? wholeAt = ReferenceEquals(w, newest) ? at : await TagDateAsync(repo, w.Name, w.ObjectId, w.Annotated, ct);
            if (wholeAt is { } wa) whole = new Deploy(w.Name, wa, w.Commit);
        }

        return new Deploy(newest.Name, at, newest.Commit)
        {
            Whole = whole,
            Tags = [.. ordered.Take(MaxDeployTags).Select(t => new DeployTag(t.Name, t.Commit, t.Whole))],
        };
    }

    /// <summary>How many of the newest deploy tags are kept, enough for months of deploys.</summary>
    private const int MaxDeployTags = 200;

    /// <summary>
    /// The tags of each prefix's listing, newest first. Those under the first prefix mark whole
    /// deploys. The prefix is part of the order, so the newest of several kinds is picked by the
    /// part after it.
    /// </summary>
    public static List<TagRef> Arrange(IEnumerable<(string Prefix, JsonElement Listing)> listings, IReadOnlyCollection<string> prefixes)
    {
        string? wholePrefix = prefixes.FirstOrDefault();
        return
        [
            .. listings
                .SelectMany(l => TagRefs(l.Listing, l.Prefix == wholePrefix))
                .OrderByDescending(t => prefixes.Aggregate(t.Name, (n, p) => n.StartsWith(p, StringComparison.Ordinal) ? n[p.Length..] : n),
                                   NaturalComparer.Instance),
        ];
    }

    /// <summary>The newest whole deploy of tags arranged newest first, null when there is none.</summary>
    public static TagRef? NewestWhole(IReadOnlyList<TagRef> ordered) => ordered.FirstOrDefault(t => t.Whole);

    /// <summary>One tag as the refs listing gives it.</summary>
    public sealed record TagRef(string Name, string ObjectId, string Commit, bool Annotated, bool Whole);

    /// <summary>
    /// The tags of a peeled refs listing, each with the commit it points at: an annotated tag's
    /// peeled id, or a lightweight tag's own id, which already names a commit.
    /// </summary>
    public static IEnumerable<TagRef> TagRefs(JsonElement listing, bool whole)
    {
        foreach (JsonElement entry in listing.GetProperty("value").EnumerateArray())
        {
            string name = (entry.GetProperty("name").GetString() ?? "").Replace("refs/tags/", "");
            string id = entry.GetProperty("objectId").GetString() ?? "";
            string? peeled = entry.TryGetProperty("peeledObjectId", out JsonElement p) && p.ValueKind == JsonValueKind.String
                ? p.GetString()
                : null;
            bool annotated = peeled is { Length: > 0 };
            yield return new TagRef(name, id, annotated ? peeled! : id, annotated, whole);
        }
    }

    /// <summary>
    /// An annotated tag's own date. A lightweight tag has none, so it is dated by the push that
    /// made it, which is when the deploy tagged it, and only failing that by its commit, which can
    /// be much older.
    /// </summary>
    private async Task<DateTimeOffset?> TagDateAsync(string repo, string name, string objectId, bool annotated, CancellationToken ct)
    {
        if (annotated)
        {
            using JsonDocument? tag = await GetJsonAsync($"{repo}/annotatedtags/{Uri.EscapeDataString(objectId)}?api-version=7.0-preview.1", ct);
            return tag is not null && tag.RootElement.TryGetProperty("taggedBy", out JsonElement by)
                   && by.TryGetProperty("date", out JsonElement d) && d.TryGetDateTimeOffset(out DateTimeOffset tagged)
                ? tagged
                : null;
        }

        using (JsonDocument? pushes = await GetJsonAsync(
                   $"{repo}/pushes?searchCriteria.refName={Uri.EscapeDataString($"refs/tags/{name}")}&$top=1&api-version=7.0", ct))
        {
            if (pushes is not null && pushes.RootElement.TryGetProperty("value", out JsonElement value)
                && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0
                && value[0].TryGetProperty("date", out JsonElement pushed) && pushed.TryGetDateTimeOffset(out DateTimeOffset at))
                return at;
        }

        using JsonDocument? commit = await GetJsonAsync($"{repo}/commits/{Uri.EscapeDataString(objectId)}?api-version=7.0", ct);
        return commit is not null && commit.RootElement.TryGetProperty("committer", out JsonElement c)
               && c.TryGetProperty("date", out JsonElement cd) && cd.TryGetDateTimeOffset(out DateTimeOffset committed)
            ? committed
            : null;
    }

    /// <summary>
    /// A GET whose body is JSON, or null when it fails. Only a 401 raises <see cref="AuthFailed"/>:
    /// a 403 here is one pull request or repository the token may not read, not a lapsed sign-in.
    /// </summary>
    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        Log.Info($"GET {url}");
        var resp = await _http.GetTimedAsync(url, ct);
        Log.Info($"  → {(int)resp.StatusCode} {resp.ReasonPhrase}");

        if (!resp.IsSuccessStatusCode)
        {
            Log.Error($"  Body: {Truncate(await resp.Content.ReadAsStringAsync(ct), 400)}");
            if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized)
                AuthFailed?.Invoke(resp.StatusCode.ToString());
            return null;
        }

        return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    public void Dispose() => _http.Dispose();
}
