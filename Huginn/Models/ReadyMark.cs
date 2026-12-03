using System;

namespace Huginn.Models;

/// <summary>
/// An agent's word that a pull request is ready to merge, on the head it checked. It holds only
/// while that is still the pull request's head, so a push after it says nothing about the new
/// commits.
/// </summary>
public sealed class ReadyMark
{
    public int PullRequestId { get; set; }

    /// <summary>The source commit the agent checked, in full or as a prefix of at least 7.</summary>
    public string Head { get; set; } = "";

    /// <summary>Who says so, e.g. "Lily (agent-2)".</summary>
    public string Agent { get; set; } = "";

    /// <summary>Anything the person merging should know first, in a line. Empty for nothing.</summary>
    public string Note { get; set; } = "";

    public DateTimeOffset MarkedAt { get; set; }
}
