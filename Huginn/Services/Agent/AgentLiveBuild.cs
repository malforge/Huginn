namespace Huginn.Services.Agent;

/// <summary>The server build answering one watched resource, as an agent reads it.</summary>
public sealed class AgentLiveBuild
{
    /// <summary>The resource, as its findings name it.</summary>
    public string Source { get; set; } = "";

    /// <summary>The commit that answered most of the last half hour's requests.</summary>
    public string Commit { get; set; } = "";

    /// <summary>That commit's part of the requests that named one, 0 to 1. Below 1 while a deploy rolls out.</summary>
    public double Share { get; set; }
}
