namespace Huginn.Models;

/// <summary>
/// The pull request and work item a crash's notes point at, in Azure DevOps' own mention syntax:
/// "!123" for a pull request and "#123" for a work item.
/// </summary>
public sealed record WorkReference(int? PullRequestId, int? WorkItemId)
{
    public static readonly WorkReference None = new(null, null);
}
