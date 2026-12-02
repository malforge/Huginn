using System.Globalization;
using Huginn.Models;

namespace Huginn.ViewModels;

/// <summary>One line of the active-users chart as a row of its tooltip.</summary>
/// <param name="Index">Which line it is, which decides its color.</param>
public sealed class ActiveUsersRow(ActiveUsers users, int index)
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    /// <summary>Where the count comes from, and what one of them is, e.g. "Sentry · devices".</summary>
    public string Source { get; } = $"{users.Source} · {users.Counts}";

    public string Day { get; } = Count(users.Last24h);

    public string Week { get; } = Count(users.Last7d);

    // A device count over a month or two counts reinstalls as people, so it is left blank.
    public string Month { get; } = users.CountsPeopleOverTime ? Count(users.Last30d) : "";

    public string TwoMonths { get; } = users.CountsPeopleOverTime && users.Last60d is { } two
        ? Count(two) + (users.Reach is { Days: < 60 } reach ? $" ({reach.Days} days)" : "")
        : "";

    public bool IsFirst { get; } = index % 3 == 0;

    public bool IsSecond { get; } = index % 3 == 1;

    public bool IsThird { get; } = index % 3 == 2;

    private static string Count(int? n) => n is { } v ? v.ToString("N0", English) : "";
}
