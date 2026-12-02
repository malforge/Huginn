namespace Huginn.Models;

/// <summary>
/// The newest release of one app on one platform, which is what "the app as shipped now" means
/// there. Crashes are judged against it.
/// </summary>
/// <param name="Package">
/// The app's package, from the release name. One project can hold several apps, each shipping
/// on its own schedule.
/// </param>
/// <param name="Platform">The operating system Sentry reports, e.g. "iOS" or "Android".</param>
/// <param name="Release">The full release name, as a Sentry search for it needs.</param>
/// <param name="Users">People with any event on it in the window it was picked from.</param>
/// <param name="SharesProject">Another app reports to the same project, so the label names the package.</param>
/// <param name="Previous">
/// The full name of the newest release of the same app and platform with a lower version, which
/// the current one is measured against. Empty when none was seen.
/// </param>
/// <param name="Created">When Sentry made the release. Null when that could not be read.</param>
public sealed record CurrentRelease(
    string Project, string Package, string Platform, string Release, string Version, int Users,
    bool SharesProject = false, string Previous = "", System.DateTimeOffset? Created = null)
{
    /// <summary>
    /// The release and platform together. Two platforms can ship under one release name, and
    /// what each reaches is counted apart.
    /// </summary>
    public string Key => $"{Release}|{Platform}";

    public string Label => SharesProject && Package.Length > 0
        ? $"{Package} {Platform} {Version}"
        : $"{Platform} {Version}";
}
