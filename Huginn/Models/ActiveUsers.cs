using System;
using System.Collections.Generic;
using System.Linq;

namespace Huginn.Models;

/// <summary>How many people use the app, as one source counts them.</summary>
/// <param name="Source">Where the count comes from, e.g. "Sentry" or a resource's name.</param>
/// <param name="Counts">What one of them is, e.g. "devices" or "logged in".</param>
/// <param name="Daily">Distinct people per complete day, oldest first. Null on a day without a reading.</param>
/// <param name="FirstDay">The day <paramref name="Daily"/> starts on.</param>
/// <param name="CrashFreeDaily">Share of people who did not crash, per day alongside <paramref name="Daily"/>. Null where not known.</param>
/// <param name="Last60d">
/// People over two months, which is what reaches those who open the app only now and then,
/// once a month or less, and who a day or a week leaves out.
/// </param>
/// <param name="Exact">Counted by the server from its own records, rather than from sampled telemetry.</param>
/// <param name="CountsPeopleOverTime">
/// Its long spans count people. A device id resets when the app is reinstalled or its data is
/// cleared, so over a month or two one person becomes several devices and the count runs far
/// above the people there are. Such a source is shown per day and per week only.
/// </param>
public sealed record ActiveUsers(
    string Source, string Counts, int? Last24h, int? Last7d, int? Last30d,
    IReadOnlyList<int?> Daily, DateOnly FirstDay, int? Last60d = null, IReadOnlyList<double?>? CrashFreeDaily = null,
    bool CountsPeopleOverTime = true, bool Exact = false)
{
    /// <summary>The last day <see cref="Daily"/> covers.</summary>
    public DateOnly LastDay => FirstDay.AddDays(Daily.Count - 1);

    /// <summary>Enough days with a reading to draw a line through.</summary>
    public bool HasLine => Daily.Count(d => d is not null) > 1;

    /// <summary>
    /// The longest span it counts people over, and how many days of records that span really
    /// rests on: a source that began recording within it has only so many, and its count is a
    /// count over those. Null for a device count, whose long spans are not people.
    /// </summary>
    public (int People, int Days)? Reach =>
        !CountsPeopleOverTime ? null
        : Last60d is { } two ? (two, Math.Min(60, Daily.Count + 1))
        : Last30d is { } month ? (month, Math.Min(30, Daily.Count + 1))
        : null;
}
