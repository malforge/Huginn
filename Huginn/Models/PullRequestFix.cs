namespace Huginn.Models;

/// <summary>A pull request named as a crash's fix, as Azure DevOps has it now.</summary>
/// <param name="Status">"active", "completed" or "abandoned".</param>
/// <param name="OnReleasedBranch">
/// Its merge is on the branch releases ship from. Null when that could not be checked: no branch
/// is set, or the pull request is not merged.
/// </param>
public sealed record PullRequestFix(int Id, string Status, bool? OnReleasedBranch);
