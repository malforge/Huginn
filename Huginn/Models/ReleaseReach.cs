using System.Collections.Generic;

namespace Huginn.Models;

/// <summary>People each issue reached on one release, over the last day and the last week, by issue id.</summary>
public sealed record ReleaseReach(Dictionary<string, int> Day, Dictionary<string, int> Week);
