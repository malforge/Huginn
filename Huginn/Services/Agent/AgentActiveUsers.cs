using System;
using System.Collections.Generic;

namespace Huginn.Services.Agent;

/// <summary>How many people use the watched apps, as one source counts them.</summary>
public sealed class AgentActiveUsers
{
    /// <summary>Where the count comes from: "Sentry", or the Application Insights resource.</summary>
    public string Source { get; set; } = "";

    /// <summary>
    /// What one of them is: "devices" (Sentry sessions), "signed in" (authenticated users on the
    /// server, once per person) or "logged in" (the server's own count of people who logged in,
    /// quick login included, over the 24 hours, 7 or 30 days before its daily run; reopening an
    /// app that is still signed in is not counted).
    /// </summary>
    public string Counts { get; set; } = "";

    public int? Last24h { get; set; }

    public int? Last7d { get; set; }

    /// <summary>
    /// For a "devices" source this is not people: a device id resets on reinstall, so over a
    /// month or more one person counts several times. See <see cref="CountsPeopleOverTime"/>.
    /// </summary>
    public int? Last30d { get; set; }

    /// <summary>Counted by the server from its own records rather than from sampled telemetry.</summary>
    public bool Exact { get; set; }

    /// <summary>The 30- and 60-day counts count people. False for a device count.</summary>
    public bool CountsPeopleOverTime { get; set; }

    /// <summary>Days the longest count of people really covers; fewer where the source began recording later. Absent for a device count.</summary>
    public int? CoveredDays { get; set; }

    /// <summary>Two months, which reaches those who open the app only once a month or less.</summary>
    public int? Last60d { get; set; }

    /// <summary>Distinct people per complete day, oldest first, starting on <see cref="FirstDay"/>. Null on a day without a reading.</summary>
    public IReadOnlyList<int?> Daily { get; set; } = [];

    public DateOnly FirstDay { get; set; }

    /// <summary>
    /// Share of people who did not crash, per day alongside <see cref="Daily"/>, 0 to 1, apps
    /// weighted by their people. Null on a day without sessions. Absent for a source without sessions.
    /// </summary>
    public IReadOnlyList<double?>? CrashFreeDaily { get; set; }
}
