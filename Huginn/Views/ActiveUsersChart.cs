using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Huginn.Models;

namespace Huginn.Views;

/// <summary>
/// People per day over the last two months, one line per source, on one scale so the sources can be
/// compared. Each line ends in its latest day's count, the month's reach is in the corner, and
/// the exact spans are in the tooltip.
/// </summary>
/// <remarks>
/// Drawn rather than written: the window is mostly words already, and a month of days reads at
/// a glance as a shape, the weekly rhythm included, where thirty numbers would not.
/// </remarks>
public sealed class ActiveUsersChart : Control
{
    public static readonly StyledProperty<IReadOnlyList<ActiveUsers>?> SeriesProperty =
        AvaloniaProperty.Register<ActiveUsersChart, IReadOnlyList<ActiveUsers>?>(nameof(Series));

    public IReadOnlyList<ActiveUsers>? Series
    {
        get => GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    static ActiveUsersChart() => AffectsRender<ActiveUsersChart>(SeriesProperty);

    /// <summary>One color per source, in order. None is a health level's, so a line never reads as a warning.</summary>
    private static readonly IBrush[] Colors =
    [
        new SolidColorBrush(Color.Parse("#FF7FB2E5")),
        new SolidColorBrush(Color.Parse("#FFC792EA")),
        new SolidColorBrush(Color.Parse("#FF4EC9B0")),
    ];

    /// <summary>Room at the right for each line's latest count.</summary>
    private const double LabelWidth = 40;

    /// <summary>The band at the top for the reach figures, which the lines stay below.</summary>
    private const double HeaderHeight = 15;

    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    public override void Render(DrawingContext context)
    {
        // Filled, if invisibly, so the whole chart answers to the pointer and shows its tooltip,
        // not only the pixels its lines cross.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        IReadOnlyList<ActiveUsers> series = [.. (Series ?? []).Where(s => s.HasLine)];
        if (series.Count == 0) return;

        double width = Bounds.Width - LabelWidth;
        double plotTop = HeaderHeight + 2;
        double height = Bounds.Height - plotTop - 2;
        if (width <= 10 || height <= 10) return;

        // Laid out by date, so each source's days line up with the others' whatever span each covers.
        DateOnly start = series.Min(s => s.FirstDay);
        DateOnly end = series.Max(s => s.LastDay);
        double span = Math.Max(1, end.DayNumber - start.DayNumber);
        double top = Math.Max(1, series.Max(s => s.Daily.Max() ?? 0));
        List<(double Y, double Height)> labels = [];

        for (int n = 0; n < series.Count; n++)
        {
            ActiveUsers source = series[n];
            IBrush brush = Colors[n % Colors.Length];
            Pen pen = new(brush, 1.5);

            Point Of(int i) => new(
                (source.FirstDay.AddDays(i).DayNumber - start.DayNumber) * width / span,
                plotTop + height - source.Daily[i]!.Value / top * height);

            // A day without a reading breaks the line rather than being drawn across.
            StreamGeometry line = new();
            using (StreamGeometryContext g = line.Open())
            {
                bool open = false;
                for (int i = 0; i < source.Daily.Count; i++)
                {
                    if (source.Daily[i] is null)
                    {
                        if (open) g.EndFigure(false);
                        open = false;
                        continue;
                    }

                    if (open) g.LineTo(Of(i));
                    else g.BeginFigure(Of(i), false);
                    open = true;
                }
                if (open) g.EndFigure(false);
            }
            context.DrawGeometry(null, pen, line);

            int lastAt = source.Daily.Count - 1;
            while (source.Daily[lastAt] is null) lastAt--;
            Point last = Of(lastAt);
            context.DrawEllipse(brush, null, last, 2, 2);

            FormattedText label = new(
                Short(source.Daily[lastAt]!.Value), English, FlowDirection.LeftToRight, Typeface.Default, 10, brush);

            // Labels ending close together would print over each other, so each steps clear of
            // the ones already placed, down first, then up, until it overlaps none.
            double y = Math.Clamp(last.Y - label.Height / 2, plotTop, Bounds.Height - label.Height);
            for (int tries = 0; tries < labels.Count * 2 + 1 && labels.Any(l => Math.Abs(l.Y - y) < label.Height); tries++)
            {
                double below = labels.Max(l => l.Y) + label.Height;
                double above = labels.Min(l => l.Y) - label.Height;
                y = below <= Bounds.Height - label.Height ? below : Math.Max(plotTop, above);
            }
            labels.Add((y, label.Height));
            context.DrawText(label, new Point(width + 4, y));
        }

        // A day is not the reach: many people open the app only now and then, a month or more
        // apart, so the longest count of people is shown beside it, in each line's color, top
        // left where the lines do not go, over the days it really rests on.
        double x = 0;
        for (int n = 0; n < series.Count; n++)
        {
            if (series[n].Reach is not { } reach) continue;

            FormattedText figure = new(
                (x == 0 ? "" : "   ") + Short(reach.People), English, FlowDirection.LeftToRight, Typeface.Default, 10,
                Colors[n % Colors.Length]);
            context.DrawText(figure, new Point(x, 0));
            x += figure.Width;

            FormattedText days = new(
                $" people in {reach.Days} days", English, FlowDirection.LeftToRight, Typeface.Default, 10, Brushes.Gray);
            context.DrawText(days, new Point(x, 0));
            x += days.Width;
        }
    }

    /// <summary>A count in a few characters, e.g. "30.1k".</summary>
    private static string Short(int n) =>
        n >= 10_000 ? (n / 1000.0).ToString("0.#", English) + "k"
        : n >= 1000 ? (n / 1000.0).ToString("0.0", English) + "k"
        : n.ToString(English);
}
