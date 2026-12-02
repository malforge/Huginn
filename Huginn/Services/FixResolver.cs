using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>
/// Settles each crash's fix state from its assignee, the references in its notes, and the pull
/// request those name, read from Azure DevOps.
/// </summary>
public sealed class FixResolver
{
    /// <summary>How long a pull request's state stays good. A released one stays released.</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>Pull requests read per poll, so a backlog of notes fills in over several polls.</summary>
    private const int MaxLookupsPerPoll = 20;

    private readonly Dictionary<(int Id, string Branch), (DateTimeOffset Read, PullRequestFix? Fix)> _cache = [];


    /// <param name="client">Null when Azure DevOps is off or not signed in: references then say someone is on it, no more.</param>
    /// <param name="cutDay">The day of the week releases are cut, or null when none is set.</param>
    /// <param name="settings">Where the first sighting of each released fix is kept.</param>
    public async Task ResolveAsync(
        AdoApiClient? client, AppSettings settings, IEnumerable<SentryIssueItem> issues, CancellationToken ct)
    {
        string releasedBranch = settings.SentryReleasedBranch;
        DayOfWeek? cutDay = settings.SentryReleaseCutDay;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateOnly? nextCut = FixStates.NextCut(cutDay, DateOnly.FromDateTime(DateTime.Now));
        int looked = 0;

        foreach (SentryIssueItem issue in issues)
        {
            PullRequestFix? fix = null;
            if (issue.Reference.PullRequestId is { } id && client is not null)
            {
                var key = (id, releasedBranch);
                bool fresh = _cache.TryGetValue(key, out var cached)
                             && (cached.Fix?.OnReleasedBranch == true || now - cached.Read < Lifetime);

                if (fresh)
                {
                    fix = cached.Fix;
                }
                else if (looked < MaxLookupsPerPoll)
                {
                    looked++;
                    try
                    {
                        fix = await client.GetPullRequestFixAsync(id, releasedBranch, ct);
                        _cache[key] = (now, fix);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Error($"Could not read pull request {id} for Sentry issue {issue.ShortId}: {ex.Message}");
                    }
                }
                else if (_cache.TryGetValue(key, out var stale))
                {
                    fix = stale.Fix;
                }
            }

            issue.FixState = FixStates.Decide(issue.Reference, issue.IsAssigned, fix);
            issue.FixReleasedAt = null;
            if (fix is { OnReleasedBranch: true } && issue.Reference.PullRequestId is { } released)
                issue.FixReleasedAt = settings.FirstSeenReleased(released, releasedBranch, now);
            issue.NextCut = nextCut;
        }
    }

    public void Reset() => _cache.Clear();
}
