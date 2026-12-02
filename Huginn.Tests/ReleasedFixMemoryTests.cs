using System;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

[Collection(SettingsFile.Name)]
public sealed class ReleasedFixMemoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_fix_keeps_the_time_it_was_first_seen_released_rather_than_the_latest()
    {
        AppSettings settings = new(new NoCredentials());

        DateTimeOffset first = settings.FirstSeenReleased(4321, "release", Now.AddDays(-3));
        DateTimeOffset again = settings.FirstSeenReleased(4321, "release", Now);

        Assert.Equal(Now.AddDays(-3), first);
        Assert.Equal(first, again);
    }

    [Fact]
    public void A_first_sighting_long_past_is_kept_so_an_old_failed_fix_stays_old()
    {
        AppSettings settings = new(new NoCredentials());
        settings.FirstSeenReleased(4321, "release", Now.AddDays(-400));

        Assert.Equal(Now.AddDays(-400), settings.FirstSeenReleased(4321, "release", Now));
    }
}
