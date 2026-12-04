namespace Huginn.Services.Agent;

/// <summary>A pull request, with the queue it is sitting in.</summary>
public sealed class AgentPullRequest
{
    public int Id { get; set; }

    public string Title { get; set; } = "";

    public string Repository { get; set; } = "";

    public string Author { get; set; } = "";

    public string Age { get; set; } = "";

    /// <summary>Why it is listed: ready-to-merge, awaiting-review, missing-reviewers,
    /// failed-validation (blocked: a failed or stalled gate, or a merge conflict), autocomplete-off,
    /// mine or acknowledged.</summary>
    public string Queue { get; set; } = "";

    public bool IsDraft { get; set; }

    /// <summary>The source branch's newest commit, as Huginn last read it.</summary>
    public string Head { get; set; } = "";

    /// <summary>Azure DevOps' trial merge, e.g. succeeded or conflicts.</summary>
    public string MergeStatus { get; set; } = "";

    /// <summary>Who marked it ready to merge, while the mark holds.</summary>
    public string? ReadyBy { get; set; }

    public string? ReadyNote { get; set; }

    /// <summary>A mark an agent set that no longer holds, and why, e.g. "its head is now aa11bb2, not the 9322800 that was checked".</summary>
    public string? ReadyDropped { get; set; }

    public string Votes { get; set; } = "";

    public string Pipeline { get; set; } = "";

    public string Url { get; set; } = "";
}
