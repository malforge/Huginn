using System;
using System.Collections.Generic;

namespace Huginn.Models;

/// <summary>The newest deploy, as the tag it left on the server's repository says.</summary>
/// <param name="Commit">The commit the tag points at, empty when not known.</param>
public sealed record Deploy(string Tag, DateTimeOffset At, string Commit = "")
{
    /// <summary>The newest whole deploy, this one when it is whole. Null when none is known.</summary>
    public Deploy? Whole { get; init; }

    /// <summary>The deploy tags found, newest first.</summary>
    public IReadOnlyList<DeployTag> Tags { get; init; } = [];
}
