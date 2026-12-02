using System.Globalization;

namespace Huginn.Models;

/// <summary>Sessions on one release: how many people used it, and the share who never crashed.</summary>
/// <param name="CrashFreeUsers">Between 0 and 1. Null when the release has no sessions to judge by.</param>
public sealed record ReleaseHealth(double? CrashFreeUsers, int Users)
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    public string Summary => CrashFreeUsers is { } rate
        ? $"{(rate * 100).ToString("0.0", English)}% crash-free of {Users.ToString("N0", English)} users"
        : "";
}
