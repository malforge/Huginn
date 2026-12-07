namespace Huginn.Models;

/// <summary>Where a crash's fix stands, from nobody on it to shipped.</summary>
public enum FixState
{
    /// <summary>Nobody is assigned and nothing is referenced.</summary>
    Unowned,

    /// <summary>Someone has it, or a work item or an open pull request is on it.</summary>
    InProgress,

    /// <summary>Someone has it, but a note says the fix waits on something outside their hands.</summary>
    Blocked,

    /// <summary>The pull request with the fix is merged, but not yet on the branch releases ship from.</summary>
    FixedNotReleased,

    /// <summary>The fix is on the branch releases ship from.</summary>
    Released,
}
