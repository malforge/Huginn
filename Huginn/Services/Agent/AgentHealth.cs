using System.Collections.Generic;

namespace Huginn.Services.Agent;

/// <summary>How the shipped app is doing as a whole, and per current release.</summary>
public sealed class AgentHealth
{
    /// <summary>green, amber or red. Red is bad and nobody on it; amber is bad and owned, or slipping.</summary>
    public string Level { get; set; } = "green";

    /// <summary>Why, in one phrase.</summary>
    public string Detail { get; set; } = "";

    public List<AgentReleaseTile> Releases { get; set; } = [];

    /// <summary>The server judged against its newest deploy. Absent while Application Insights has not been read.</summary>
    public AgentServerTile? Server { get; set; }
}
