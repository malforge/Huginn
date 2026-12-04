namespace Huginn.Models;

/// <summary>One branch policy as Azure DevOps evaluated it on a pull request.</summary>
/// <param name="Type">The policy's kind, e.g. "Build", "Minimum number of reviewers" or "Comment requirements".</param>
/// <param name="Name">The name it was given, e.g. a build policy's display name. Empty when it has none.</param>
/// <param name="Status">approved, rejected, queued, running, notApplicable, broken, or expired and not-started for a stalled build.</param>
/// <param name="IsBlocking">Whether it has to pass before the pull request can be completed.</param>
public sealed record PolicyEvaluation(string Type, string Name, string Status, bool IsBlocking)
{
    /// <summary>Passed, or does not apply to this pull request.</summary>
    public bool Passed => Status is "approved" or "notApplicable";

    /// <summary>How it is named on a card: its own name where it has one.</summary>
    public string Label => Name.Length > 0 ? Name : Type;
}
