using System.Collections.Generic;

namespace Huginn.Services.Agent;

/// <summary>A pull request, with the queue it is sitting in.</summary>
public sealed class AgentPullRequest
{
    public int Id { get; set; }

    public string Title { get; set; } = "";

    public string Repository { get; set; } = "";

    public string Author { get; set; } = "";

    public string Age { get; set; } = "";

    /// <summary>Why it is listed: ready-to-complete, awaiting-review, missing-reviewers,
    /// failed-validation (blocked: a failed or stalled gate, or a merge conflict), autocomplete-off,
    /// mine or acknowledged.</summary>
    public string Queue { get; set; } = "";

    public bool IsDraft { get; set; }

    /// <summary>The source branch's newest commit, as Huginn last read it.</summary>
    public string Head { get; set; } = "";

    /// <summary>Azure DevOps' trial merge, e.g. succeeded or conflicts.</summary>
    public string MergeStatus { get; set; } = "";

    /// <summary>
    /// Azure DevOps would let it be completed, but for the policies Huginn's settings let it
    /// still wait on, which <see cref="WaitingOn"/> names.
    /// </summary>
    public bool ReadyToComplete { get; set; }

    /// <summary>The policies a ready pull request still waits on, e.g. "Minimum number of reviewers".</summary>
    public List<string>? WaitingOn { get; set; }

    /// <summary>The blocking policies not passed, by name, e.g. "Comment requirements: rejected".</summary>
    public List<string>? Unpassed { get; set; }

    public string Votes { get; set; } = "";

    public string Pipeline { get; set; } = "";

    public string Url { get; set; } = "";
}
