using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Huginn.Models;

/// <summary>
/// What a pull request's build gates come to. Stalled is a gate that will not move until someone
/// queues it: a build that expired, or one never started.
/// </summary>
public enum PipelineState { None, Running, Succeeded, Failed, Stalled }

public sealed partial class PullRequestItem : ObservableObject
{
    public int PullRequestId { get; init; }
    public string Title { get; init; } = "";
    public string Status { get; init; } = "";
    public string CreatedByName { get; init; } = "";
    public string RepositoryName { get; init; } = "";
    public string RepositoryId { get; init; } = "";
    public DateTime CreationDate { get; init; }
    public List<ReviewerInfo> Reviewers { get; init; } = [];
    public List<PipelineCheck> Checks { get; set; } = [];
    public PipelineState PipelineStatus { get; set; } = PipelineState.None;
    public bool IsAutoCompleteSet { get; init; }
    public bool IsDraft { get; init; }

    /// <summary>The source branch's newest commit, which an agent's ready mark has to name.</summary>
    public string HeadCommit { get; init; } = "";

    /// <summary>Azure DevOps' trial merge: succeeded, conflicts, queued, and so on. Empty when not given.</summary>
    public string MergeStatus { get; init; } = "";

    /// <summary>Every branch policy as Azure DevOps evaluated it.</summary>
    public List<PolicyEvaluation> Policies { get; set; } = [];

    /// <summary>The evaluations were read. Until they are, nothing is known to have passed.</summary>
    public bool PoliciesRead { get; set; }

    /// <summary>Azure DevOps would let it be completed, but for the policies it may still wait on.</summary>
    public bool IsReadyToComplete { get; set; }

    /// <summary>The policies a ready pull request still waits on, among those it may.</summary>
    public IReadOnlyList<string> ReadyWaitingOn { get; set; } = [];

    /// <summary>What a ready card says.</summary>
    public string ReadyLine => !IsReadyToComplete ? ""
        : ReadyWaitingOn.Count == 0 ? "Can be completed now"
        : $"Waiting only on {string.Join(", ", ReadyWaitingOn)}";

    /// <summary>User has acknowledged this PR: kept in the list but excluded from the badge.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AcknowledgeTooltip))]
    private bool _isAcknowledged;

    public string AcknowledgeTooltip => IsAcknowledged
        ? "Unacknowledge: bring back into the badge"
        : "Acknowledge: hide from the badge until something changes";

    /// <summary>Computed during categorization: set when the current user has voted approved/approved-with-suggestions.</summary>
    public bool IsApprovedByMe { get; set; }

    public string PipelineIcon => PipelineStatus switch
    {
        PipelineState.Running => "⏳",
        PipelineState.Succeeded => "✅",
        PipelineState.Failed => "❌",
        PipelineState.Stalled => "⚠",
        _ => "",
    };

    public string PipelineLabel => PipelineStatus switch
    {
        PipelineState.Running => Checks.Count(c => c.State is "running" or "queued") is var n && n > 0
            ? $"{n} gate{(n > 1 ? "s" : "")} running"
            : "Gates running",
        PipelineState.Succeeded => "All gates passed",
        PipelineState.Failed => Checks.Count(c => c.State is "rejected" or "broken") is var n && n > 0
            ? $"{n} gate{(n > 1 ? "s" : "")} failed"
            : "Gates failed",
        PipelineState.Stalled => StalledLabel,
        _ => "",
    };

    /// <summary>The gates waiting to be queued, e.g. "2 gates expired, 1 not started".</summary>
    private string StalledLabel
    {
        get
        {
            int expired = Checks.Count(c => c.State == "expired"), unstarted = Checks.Count(c => c.State == "not-started");
            string Gates(int n) => $"{n} gate{(n > 1 ? "s" : "")}";
            return (expired, unstarted) switch
            {
                (> 0, > 0) => $"{Gates(expired)} expired, {unstarted} not started",
                (> 0, _) => $"{Gates(expired)} expired",
                (_, > 0) => $"{Gates(unstarted)} not started",
                _ => "Gates waiting to be queued",
            };
        }
    }

    public bool HasPipelineStatus => PipelineStatus != PipelineState.None;

    /// <summary>Azure DevOps cannot merge it without someone resolving the conflict, and runs no gates until then.</summary>
    public bool HasMergeConflict => string.Equals(MergeStatus, "conflicts", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What keeps it from merging, for a card in the blocked section. A conflict comes first, since
    /// gates that never started on a conflicted pull request are waiting on it.
    /// </summary>
    public string BlockedNote => HasMergeConflict
        ? PipelineStatus == PipelineState.Stalled ? "Merge conflict: its gates cannot run until it is resolved" : "Merge conflict"
        : PipelineLabel;

    public string Age
    {
        get
        {
            var span = DateTime.UtcNow - CreationDate;
            if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d ago";
            if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h ago";
            return $"{(int)span.TotalMinutes}m ago";
        }
    }

    public string VoteSummary
    {
        get
        {
            var votes = Reviewers.Where(r => r.Vote != 0).ToList();
            if (votes.Count == 0) return "No votes yet";
            return string.Join("  ", votes.Select(v =>
                $"{v.ShortName} {v.VoteIcon}"));
        }
    }

    public string DevOpsUrl(string webBaseUrl) =>
        $"{webBaseUrl}/_git/{Uri.EscapeDataString(RepositoryName)}/pullrequest/{PullRequestId}";
}

public sealed class PipelineCheck
{
    public string Name { get; init; } = "";
    public string State { get; init; } = "";
    public string Description { get; init; } = "";
}

public sealed class ReviewerInfo
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string UniqueName { get; init; } = "";
    public int Vote { get; init; }

    public string ShortName => DisplayName.Split(' ')[0];

    public string VoteIcon => Vote switch
    {
        10 => "✅",
        5 => "✅~",
        -5 => "⏳",
        -10 => "❌",
        _ => "○",
    };

    public string VoteLabel => Vote switch
    {
        10 => "Approved",
        5 => "Approved with suggestions",
        0 => "No vote",
        -5 => "Waiting for author",
        -10 => "Rejected",
        _ => "Unknown",
    };
}
