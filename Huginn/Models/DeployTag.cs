namespace Huginn.Models;

/// <summary>A deploy tag and the commit it points at.</summary>
/// <param name="IsWhole">Whether it marks a whole deploy, under the first prefix, rather than a partial one.</param>
public sealed record DeployTag(string Tag, string Commit, bool IsWhole);
