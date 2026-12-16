using System.Collections.Generic;

namespace Huginn.Models;

/// <summary>The server judged: which deploy is live, and its worst failure on the app as shipped.</summary>
public sealed class ServerTile
{
    public Deploy? Deploy { get; init; }

    /// <summary>The build answering each watched resource that names one.</summary>
    public IReadOnlyList<LiveBuild> Live { get; init; } = [];

    public HealthLevel Level { get; init; }

    /// <summary>What made it amber or red, one phrase each. Empty when green.</summary>
    public IReadOnlyList<string> Reasons { get; init; } = [];

    /// <summary>The worst failure that counts, or null when none does.</summary>
    public ServiceFinding? Worst { get; init; }

    /// <summary>The whole tile in one line, readable at a glance.</summary>
    public string Line { get; init; } = "";

    public bool IsRed => Level == HealthLevel.Red;

    public bool IsAmber => Level == HealthLevel.Amber;

    public string Tip => Reasons.Count == 0 ? "Nothing on the server needs you" : string.Join("\n", Reasons);
}
