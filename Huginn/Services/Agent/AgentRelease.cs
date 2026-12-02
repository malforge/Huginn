namespace Huginn.Services.Agent;

/// <summary>The newest release of a watched project on one platform: the app as shipped now.</summary>
public sealed class AgentRelease
{
    public string Project { get; set; } = "";

    /// <summary>The app's package, from the release name. A project can hold several apps.</summary>
    public string Package { get; set; } = "";

    /// <summary>The operating system Sentry reports, e.g. "iOS" or "Android".</summary>
    public string Platform { get; set; } = "";

    /// <summary>The version without package or build, e.g. "4.12.1".</summary>
    public string Version { get; set; } = "";

    /// <summary>
    /// How a crash names it, e.g. "iOS 4.12.1", with the package first when another app shares
    /// the project.
    /// </summary>
    public string Label { get; set; } = "";

    /// <summary>The full release name, as Sentry knows it.</summary>
    public string Release { get; set; } = "";

    /// <summary>People with any event on it in the last 7 days.</summary>
    public int Users { get; set; }

    /// <summary>Share of people on it who did not crash in the last 24 hours, 0 to 1. Absent without sessions.</summary>
    public double? CrashFreeUsers24h { get; set; }

    /// <summary>People with a session on it in the last 24 hours.</summary>
    public int SessionUsers24h { get; set; }

    /// <summary>The rate in words, e.g. "98.1% crash-free of 2,400 users". Empty without sessions.</summary>
    public string Health { get; set; } = "";
}
