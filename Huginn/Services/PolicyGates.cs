using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>Reads a pull request's build policy evaluations into the gates its card shows.</summary>
public static class PolicyGates
{
    /// <summary>
    /// The build gates and what they come to. Other policies, a minimum number of reviewers
    /// among them, are left out: they are people's to arrange, not something a build settles.
    /// </summary>
    /// <remarks>
    /// Azure DevOps reports two stuck gates as queued, alongside one whose build really is
    /// queued: a build that expired, whose context says isExpired, and one never started, whose
    /// context names build 0. Neither moves until someone queues it, so both read as stalled.
    /// </remarks>
    public static (List<PipelineCheck> Checks, PipelineState State) Read(JsonElement evaluations)
    {
        List<PipelineCheck> checks = [];
        foreach (JsonElement eval in evaluations.GetProperty("value").EnumerateArray())
        {
            string type = "", name = "";
            if (eval.TryGetProperty("configuration", out JsonElement config))
            {
                if (config.TryGetProperty("type", out JsonElement t) && t.TryGetProperty("displayName", out JsonElement dn))
                    type = dn.GetString() ?? "";
                if (config.TryGetProperty("settings", out JsonElement s) && s.TryGetProperty("displayName", out JsonElement sdn)
                    && sdn.ValueKind == JsonValueKind.String)
                    name = sdn.GetString() ?? "";
            }

            if (!type.Contains("Build", StringComparison.OrdinalIgnoreCase)) continue;

            string status = eval.TryGetProperty("status", out JsonElement st) ? st.GetString() ?? "" : "";
            if (status == "queued" && eval.TryGetProperty("context", out JsonElement context) && context.ValueKind == JsonValueKind.Object)
            {
                if (context.TryGetProperty("isExpired", out JsonElement expired) && expired.ValueKind == JsonValueKind.True)
                    status = "expired";
                else if (context.TryGetProperty("buildId", out JsonElement build) && build.ValueKind == JsonValueKind.Number
                         && build.GetInt64() == 0)
                    status = "not-started";
            }

            checks.Add(new PipelineCheck { Name = name, State = status, Description = $"{type}: {status}" });
        }

        return (checks, Overall(checks));
    }

    private static PipelineState Overall(List<PipelineCheck> checks)
    {
        if (checks.Count == 0) return PipelineState.None;
        if (checks.Any(c => c.State is "rejected" or "broken")) return PipelineState.Failed;
        if (checks.Any(c => c.State is "expired" or "not-started")) return PipelineState.Stalled;
        if (checks.All(c => c.State is "approved")) return PipelineState.Succeeded;
        return PipelineState.Running;
    }
}
