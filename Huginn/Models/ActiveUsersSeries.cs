using System;
using System.Collections.Generic;

namespace Huginn.Models;

/// <summary>People over a span, and per complete day within it.</summary>
/// <param name="Total">Distinct people over the whole span.</param>
/// <param name="Daily">Distinct people per day, oldest first, without the day still in progress.</param>
/// <param name="FirstDay">The day the series starts on.</param>
/// <param name="CrashFreeDaily">
/// Share of people who did not crash, per day alongside <paramref name="Daily"/>, 0 to 1, the
/// projects weighted by their people. Null on a day without sessions. Empty when not asked for.
/// </param>
public sealed record ActiveUsersSeries(int Total, IReadOnlyList<int> Daily, DateOnly FirstDay,
    IReadOnlyList<double?>? CrashFreeDaily = null);
