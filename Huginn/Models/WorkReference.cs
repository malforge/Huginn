namespace Huginn.Models;

/// <summary>
/// The pull request and work item a crash's notes point at, in Azure DevOps' own mention syntax:
/// "!123" for a pull request and "#123" for a work item, and what the fix waits on when a note
/// says it is blocked.
/// </summary>
/// <param name="Blocked">The reason after "Blocked:", empty when none is given, or null when not blocked.</param>
public sealed record WorkReference(int? PullRequestId, int? WorkItemId, string? Blocked = null)
{
    public static readonly WorkReference None = new(null, null);
}
