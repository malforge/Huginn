using System;
using System.Collections.Generic;
using System.Linq;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>Whether a pull request can be completed, by Azure DevOps' own evaluation of its branch policies.</summary>
public static class ReadyToComplete
{
    /// <summary>
    /// Ready when its policies were read, it is not a draft, its trial merge succeeded, and every blocking policy passed
    /// apart from those it may still wait on. With none of those, this is Azure DevOps' own
    /// meaning of ready. A team that arranges votes itself lets it wait on the reviewer policies,
    /// so a pull request lacking only a vote still counts.
    /// </summary>
    /// <param name="mayWaitOn">Policies, by type or name in any case, that need not pass, whatever they report.</param>
    /// <returns>Whether it is ready, and the policies among those it is still waiting on.</returns>
    public static (bool Ready, IReadOnlyList<string> WaitingOn) Judge(PullRequestItem pr, IReadOnlyCollection<string> mayWaitOn)
    {
        if (!pr.PoliciesRead || pr.IsDraft || !string.Equals(pr.MergeStatus, "succeeded", StringComparison.OrdinalIgnoreCase)) return (false, []);

        List<string> waitingOn = [];
        foreach (PolicyEvaluation policy in pr.Policies.Where(p => p.IsBlocking && !p.Passed))
        {
            bool exempt = mayWaitOn.Any(m => string.Equals(m, policy.Type, StringComparison.OrdinalIgnoreCase)
                                             || string.Equals(m, policy.Name, StringComparison.OrdinalIgnoreCase));
            if (!exempt) return (false, []);
            waitingOn.Add(policy.Label);
        }

        return (true, waitingOn);
    }

    /// <summary>Marks each pull request ready or not.</summary>
    public static void Apply(IEnumerable<PullRequestItem> prs, IReadOnlyCollection<string> mayWaitOn)
    {
        foreach (PullRequestItem pr in prs)
            (pr.IsReadyToComplete, pr.ReadyWaitingOn) = Judge(pr, mayWaitOn);
    }
}
