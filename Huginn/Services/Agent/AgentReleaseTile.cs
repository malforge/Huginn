using System.Collections.Generic;

namespace Huginn.Services.Agent;

/// <summary>One current release judged.</summary>
public sealed class AgentReleaseTile
{
    public string Release { get; set; } = "";

    /// <summary>green, amber or red.</summary>
    public string Level { get; set; } = "green";

    /// <summary>The whole judgement in one line, as the strip shows it.</summary>
    public string Line { get; set; } = "";

    /// <summary>What made it amber or red.</summary>
    public List<string> Reasons { get; set; } = [];

    /// <summary>Share of people on it who did not crash since it was made, 0 to 1. Absent without sessions.</summary>
    public double? CrashFree { get; set; }

    /// <summary>The previous release's crash-free share at the same age. Absent without one.</summary>
    public double? Baseline { get; set; }

    /// <summary>People who crashed on it in the last 24 hours. Absent without sessions.</summary>
    public int? CrashingPerDay { get; set; }

    /// <summary>The short id of the crash reaching most people on it today. Empty when none.</summary>
    public string Worst { get; set; } = "";
}
