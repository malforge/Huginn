using System;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>Decides where a crash's fix stands, and says so in a phrase.</summary>
public static class FixStates
{
    /// <summary>The next day of the week a release is cut on, today included, or null when none is set.</summary>
    public static DateOnly? NextCut(DayOfWeek? cutDay, DateOnly today) =>
        cutDay is { } day ? today.AddDays(((int)day - (int)today.DayOfWeek + 7) % 7) : null;

    /// <param name="assigned">Sentry has someone on the issue.</param>
    /// <param name="pr">The referenced pull request as Azure DevOps has it, or null when there is none or it was not read.</param>
    public static FixState Decide(WorkReference reference, bool assigned, PullRequestFix? pr)
    {
        switch (pr?.Status)
        {
            case "completed":
                return pr.OnReleasedBranch == true ? FixState.Released : FixState.FixedNotReleased;
            case "active" when reference.Blocked is null:
                return FixState.InProgress;
        }

        if (reference.Blocked is not null) return FixState.Blocked;

        // An abandoned pull request is a fix that did not happen. A work item or an assignee
        // still says someone has it.
        bool someone = assigned || reference.WorkItemId is not null
                       || (reference.PullRequestId is not null && pr is null);
        return someone ? FixState.InProgress : FixState.Unowned;
    }

    /// <summary>The state as the card says it, e.g. "fixed in !4321, not released yet". Empty when unowned.</summary>
    /// <param name="nextCut">When the next release is cut, for a fix waiting on one. Null when no cut day is set.</param>
    /// <param name="waitingForBuild">
    /// A released fix reached the branch after the builds it still crashes on were made, so
    /// crashing there says nothing about the fix yet.
    /// </param>
    public static string Line(FixState state, WorkReference reference, bool onCurrentRelease, DateOnly? nextCut = null,
        bool waitingForBuild = false)
    {
        string pr = reference.PullRequestId is { } id ? $"!{id}" : "";
        string item = reference.WorkItemId is { } wi ? $"#{wi}" : "";

        return state switch
        {
            FixState.Released when onCurrentRelease && waitingForBuild => $"released in {pr} after the current build",
            FixState.Released when onCurrentRelease => $"released in {pr} but still on the current release",
            FixState.Released => $"released in {pr}",
            FixState.FixedNotReleased when nextCut is { } cut =>
                $"fixed in {pr}, not released yet · next cut {cut.ToString("ddd MMM d", System.Globalization.CultureInfo.GetCultureInfo("en-US"))}",
            FixState.FixedNotReleased => $"fixed in {pr}, not released yet",
            FixState.Blocked => $"blocked{(pr.Length > 0 ? $" in {pr}" : item.Length > 0 ? $" in {item}" : "")}"
                                + (reference.Blocked is { Length: > 0 } why ? $": {why}" : ""),
            FixState.InProgress when pr.Length > 0 => $"in progress in {pr}",
            FixState.InProgress when item.Length > 0 => $"in progress in {item}",
            FixState.InProgress => "in progress",
            _ => "",
        };
    }
}
