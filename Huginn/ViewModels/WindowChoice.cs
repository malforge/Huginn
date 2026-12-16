namespace Huginn.ViewModels;

/// <summary>
/// A preset for how far back the service rules look. Presets rather than a number of minutes,
/// because the useful values are a handful of familiar spans and nobody thinks in minutes.
/// </summary>
/// <param name="Label">How a person would say it.</param>
/// <param name="Minutes">What the query actually uses.</param>
public sealed record WindowChoice(string Label, int Minutes)
{
    /// <summary>The choice for one of <see cref="Huginn.Services.AppSettings.AppInsightsWindowChoices"/>.</summary>
    public static WindowChoice For(int minutes) => new(minutes switch
    {
        60 => "Last hour",
        180 => "Last 3 hours",
        360 => "Last 6 hours",
        720 => "Last 12 hours",
        1440 => "Last day",
        4320 => "Last 3 days",
        10080 => "Last week",
        _ => $"Last {minutes} minutes",
    }, minutes);

    public override string ToString() => Label;
}
