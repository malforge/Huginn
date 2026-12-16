using System;
using System.Collections.Generic;

namespace Huginn.Services.Agent;

/// <summary>The server judged against its newest deploy.</summary>
public sealed class AgentServerTile
{
    /// <summary>green, amber or red.</summary>
    public string Level { get; set; } = "green";

    /// <summary>The whole judgement in one line, as the strip shows it.</summary>
    public string Line { get; set; } = "";

    /// <summary>What made it amber or red.</summary>
    public List<string> Reasons { get; set; } = [];

    /// <summary>The newest deploy tag. Empty when no deploy is known.</summary>
    public string Deploy { get; set; } = "";

    public DateTimeOffset? DeployedAt { get; set; }

    /// <summary>The commit the newest deploy tag points at. Empty when not known.</summary>
    public string DeployCommit { get; set; } = "";

    /// <summary>
    /// The newest whole deploy tag, under the first prefix, the same as <see cref="Deploy"/>
    /// unless a partial deploy came after it. Live builds are judged against it and the tags since.
    /// </summary>
    public string WholeDeploy { get; set; } = "";

    /// <summary>The commit the newest whole deploy tag points at. Empty when not known.</summary>
    public string WholeDeployCommit { get; set; } = "";

    /// <summary>The build answering each watched resource whose server names one.</summary>
    public List<AgentLiveBuild> LiveBuilds { get; set; } = [];
}
