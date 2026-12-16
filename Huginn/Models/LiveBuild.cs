using System.Collections.Generic;

namespace Huginn.Models;

/// <summary>
/// The server build answering a watched resource's requests now, from the commit its
/// application_Version names after the "+", e.g. "1.0.0+82d1d71…".
/// </summary>
/// <param name="Source">The resource, as its findings name it.</param>
/// <param name="Commit">The commit that answered most of the recent requests.</param>
/// <param name="Share">That commit's part of the recent requests that named one, 0 to 1.</param>
/// <param name="Commits">Every commit seen answering recently, the most requests first.</param>
public sealed record LiveBuild(string Source, string Commit, double Share, IReadOnlyList<string> Commits)
{
    /// <summary>The commit as people quote it.</summary>
    public string Short => Commit.Length > 7 ? Commit[..7] : Commit;
}
