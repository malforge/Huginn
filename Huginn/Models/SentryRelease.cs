using System;

namespace Huginn.Models;

/// <summary>
/// A Sentry release name taken apart, e.g. "com.example.app@4.12.1+412001" into package,
/// version and build, so two releases can be put in order.
/// </summary>
/// <remarks>
/// Mobile SDKs name a release "package@version+build". Any part may be missing, and the version
/// need not be strictly numeric, so ordering falls back to text where numbers run out.
/// </remarks>
public sealed record SentryRelease(string Name, string Package, string Version, string Build)
    : IComparable<SentryRelease>
{
    public static SentryRelease Parse(string name)
    {
        string rest = name;
        string package = "";
        int at = rest.LastIndexOf('@');
        if (at >= 0)
        {
            package = rest[..at];
            rest = rest[(at + 1)..];
        }

        string build = "";
        int plus = rest.IndexOf('+');
        if (plus >= 0)
        {
            build = rest[(plus + 1)..];
            rest = rest[..plus];
        }

        return new SentryRelease(name, package, rest, build);
    }

    /// <remarks>
    /// Semantic version precedence: the core numerically, then a prerelease ("-beta.1") below the
    /// release it leads to, then the build.
    /// </remarks>
    public int CompareTo(SentryRelease? other)
    {
        if (other is null) return 1;

        (string core, string pre) = SplitPrerelease(Version);
        (string otherCore, string otherPre) = SplitPrerelease(other.Version);

        int byCore = CompareDotted(core, otherCore);
        if (byCore != 0) return byCore;

        if (pre.Length == 0 != (otherPre.Length == 0)) return pre.Length == 0 ? 1 : -1;
        int byPre = CompareDotted(pre, otherPre);
        return byPre != 0 ? byPre : CompareDotted(Build, other.Build);
    }

    private static (string Core, string Prerelease) SplitPrerelease(string version)
    {
        int dash = version.IndexOf('-');
        return dash < 0 ? (version, "") : (version[..dash], version[(dash + 1)..]);
    }

    /// <summary>Part by part, numerically where both parts are numbers.</summary>
    private static int CompareDotted(string a, string b)
    {
        string[] left = a.Split('.');
        string[] right = b.Split('.');

        for (int i = 0; i < Math.Max(left.Length, right.Length); i++)
        {
            string l = i < left.Length ? left[i] : "";
            string r = i < right.Length ? right[i] : "";

            int c = long.TryParse(l, out long ln) && long.TryParse(r, out long rn)
                ? ln.CompareTo(rn)
                : string.CompareOrdinal(l, r);

            if (c != 0) return c;
        }

        return 0;
    }
}
