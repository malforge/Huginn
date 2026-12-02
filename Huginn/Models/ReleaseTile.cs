using System.Collections.Generic;

namespace Huginn.Models;

/// <summary>One current release judged: how many people it reaches, how often it crashes, and its worst crash.</summary>
public sealed class ReleaseTile
{
    public required CurrentRelease Release { get; init; }

    public HealthLevel Level { get; init; }

    /// <summary>What made it amber or red, one phrase each. Empty when green.</summary>
    public IReadOnlyList<string> Reasons { get; init; } = [];

    /// <summary>Share of people on it who did not crash since it was released, 0 to 1. Null without sessions.</summary>
    public double? CrashFree { get; init; }

    /// <summary>The previous release's crash-free share at the same age. Null without one.</summary>
    public double? Baseline { get; init; }

    /// <summary>People who crashed on it in the last 24 hours. Null without sessions.</summary>
    public int? CrashingPerDay { get; init; }

    /// <summary>The crash reaching most people on it today, owned or not. Null when none.</summary>
    public SentryIssueItem? Worst { get; init; }

    public int WorstUsersToday { get; init; }

    /// <summary>Whether anyone is on the worst crash, in a word: "unowned", "assigned to ...", "muted".</summary>
    public string WorstOwner { get; init; } = "";

    /// <summary>The whole tile in one line, readable at a glance.</summary>
    public string Line { get; init; } = "";

    public bool IsRed => Level == HealthLevel.Red;

    public bool IsAmber => Level == HealthLevel.Amber;

    /// <summary>Why it is the color it is, for the tooltip.</summary>
    public string Tip =>
        (Worst is null ? "" : $"{Worst.ShortId}: {Worst.Title}\n")
        + (Reasons.Count == 0 ? "Nothing on this release needs you" : string.Join("\n", Reasons));

    public bool HasWorst => Worst is not null;
}
