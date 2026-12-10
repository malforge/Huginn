using System;
using System.Collections.Generic;
using System.Linq;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>
/// Decides how the server is doing for the app as shipped: green, amber or red, and why.
/// </summary>
/// <remarks>
/// Only failures count, and only those that are the server's to fix: a route failing for old
/// installs alone, or only because the caller gave up, is left out, as is anything muted, which
/// is how a known fault is acknowledged, and anything that has stopped failing. A failure that began after the newest deploy is red,
/// since the deploy is the likeliest cause and the cheapest moment to act. One already going
/// before it is amber.
/// </remarks>
public static class ServerJudge
{
    /// <summary>
    /// How far inside the window a deploy must be before "began after it" can be told apart
    /// from "was already failing when the window opened".
    /// </summary>
    private static readonly TimeSpan Margin = TimeSpan.FromHours(1);

    public static ServerTile Judge(Deploy? deploy, IEnumerable<ServiceFinding> findings, DateTimeOffset now)
    {
        List<ServiceFinding> counted =
        [
            .. findings.Where(f => !f.IsMuted && !f.IsStopped
                                   && f.Kind is FindingKind.FailureRate or FindingKind.Exception or FindingKind.Dependency
                                   && !f.IsOldInstallsOnly && !f.IsCallerGaveUp),
        ];

        HealthLevel level = HealthLevel.Green;
        List<string> reasons = [];
        ServiceFinding? worst = null;
        bool worstIsNew = false;

        foreach (ServiceFinding finding in counted)
        {
            bool isNew = IsNewSinceDeploy(finding, deploy, now);
            HealthLevel mine = isNew ? HealthLevel.Red : HealthLevel.Amber;
            reasons.Add($"{finding.Subject}: {finding.Detail}{(isNew ? ", new since the deploy" : "")}");

            if (worst is null || mine > (worstIsNew ? HealthLevel.Red : HealthLevel.Amber))
            {
                worst = finding;
                worstIsNew = isNew;
            }

            if (mine > level) level = mine;
        }

        List<string> parts = ["Server", deploy is null ? "deploy unknown" : $"{deploy.Tag} deployed {Ago(now - deploy.At)} ago"];
        if (worst is not null)
        {
            List<string> about = [worst.Subject, worst.Detail];
            if (worstIsNew) about.Add("new since the deploy");
            if (worst.HasAudience) about.Add(worst.FailedWithAppVersion == 0 ? "app version unknown" : $"{worst.FailedOnCurrentAppVersions.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("en-US"))} on current app versions");
            parts.Add($"worst: {string.Join(", ", about)}");
        }

        return new ServerTile
        {
            Deploy = deploy,
            Level = level,
            Reasons = reasons,
            Worst = worst,
            Line = string.Join(" · ", parts),
        };
    }

    /// <summary>
    /// Asked directly where it could be: nothing failed in the day before the deploy. Otherwise
    /// told from the window, which can only say so when the deploy falls well inside it.
    /// </summary>
    private static bool IsNewSinceDeploy(ServiceFinding finding, Deploy? deploy, DateTimeOffset now)
    {
        if (deploy is null) return false;
        if (finding.FailedBeforeDeploy is { } before) return before == 0;

        return finding.FirstFailed is { } first
               && deploy.At > now - TimeSpan.FromMinutes(finding.WindowMinutes) + Margin
               && first > deploy.At;
    }

    private static string Ago(TimeSpan span) =>
        span.TotalDays >= 1 ? $"{(int)span.TotalDays}d"
        : span.TotalHours >= 1 ? $"{(int)span.TotalHours}h"
        : $"{Math.Max(0, (int)span.TotalMinutes)}m";
}
