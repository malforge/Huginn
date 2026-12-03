using System;
using System.Collections.Generic;
using System.Linq;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>Whether an agent's ready-to-merge mark still holds against what Huginn sees of the pull request.</summary>
public static class ReadyToMerge
{
    /// <summary>The shortest head prefix taken as naming one commit.</summary>
    public const int MinimumHead = 7;

    /// <summary>
    /// Why the mark no longer holds, or null when it does. Gates still running do not drop it: a
    /// required build that expires is queued again without anything having changed.
    /// </summary>
    public static string? Refusal(PullRequestItem pr, ReadyMark mark)
    {
        string head = mark.Head.Trim();
        if (head.Length < MinimumHead) return $"the head given, {head}, is shorter than {MinimumHead} characters";
        if (pr.HeadCommit.Length == 0) return "Huginn has not read its head yet";
        if (!pr.HeadCommit.StartsWith(head, StringComparison.OrdinalIgnoreCase))
            return $"its head is now {Short(pr.HeadCommit)}, not the {Short(head)} that was checked";
        if (pr.IsDraft) return "it is a draft";
        if (pr.PipelineStatus == PipelineState.Failed) return "a gate failed";
        if (string.Equals(pr.MergeStatus, "conflicts", StringComparison.OrdinalIgnoreCase)) return "it has merge conflicts";
        return null;
    }

    /// <summary>Gives each pull request the mark set on it while it holds, or why it no longer does.</summary>
    public static void Apply(IEnumerable<PullRequestItem> prs, IReadOnlyList<ReadyMark> marks)
    {
        Dictionary<int, ReadyMark> byId = marks.GroupBy(m => m.PullRequestId)
            .ToDictionary(g => g.Key, g => g.MaxBy(m => m.MarkedAt)!);
        foreach (PullRequestItem pr in prs)
        {
            pr.ReadyMark = null;
            pr.ReadyDropped = null;
            if (!byId.TryGetValue(pr.PullRequestId, out ReadyMark? mark)) continue;

            if (Refusal(pr, mark) is { } why) pr.ReadyDropped = why;
            else pr.ReadyMark = mark;
        }
    }

    private static string Short(string commit) => commit.Length > MinimumHead ? commit[..MinimumHead] : commit;
}
