using System.Globalization;

namespace Fx.ControlKit.Charts;

/// <summary>A colored band on a gauge's scale, or behind the bars of a <see cref="ChartType.Bullet"/>. Later bands cover earlier ones.
/// Gauges throw on a band that is not valid, and a bullet leaves it out.</summary> <param name="From">Low end of the band.</param>
/// <param name="To">High end of the band, not below <paramref name="From"/>.</param> <param name="Color">Fill color. Null draws a shade of
/// --fx-chart-band, darker for each next band.</param> <param name="Label">Name of the band, for tooltips and screen readers.</param>
public sealed record GaugeRange(double From, double To, string? Color = null, string? Label = null);
public sealed record GaugePointer(double Value, string Color = "#dc2626", string? Label = null);
public sealed record GaugeValueContext(double Value, double Min, double Max);

/// <summary>A band with the paint it is drawn in. Opacity is set only for a band without its own color.</summary>
internal readonly record struct GaugeBandPaint(GaugeRange Range, string? Color, string? Opacity);

/// <summary>Which bands are drawn, in which paint, and which one names a value. Gauges and bullets share it.</summary>
internal static class GaugeBands
{
    /// <summary>A CSS value, so it goes in a style: an SVG attribute takes no var().</summary>
    internal const string FallbackPaint = $"var(--fx-chart-band, {FallbackColor})";

    /// <summary>For drawings read by programs that know no CSS variables.</summary>
    internal const string FallbackColor = "#64748b";

    internal static bool Drawable(GaugeRange? range) =>
        range is not null && double.IsFinite(range.From) && double.IsFinite(range.To) && range.To >= range.From;

    internal static bool Unpainted(GaugeRange range) => string.IsNullOrWhiteSpace(range.Color);

    /// <summary>From 0.12 up in steps of 0.08, at most 0.5.</summary>
    internal static string FallbackOpacity(int rank) =>
        Math.Min(.5, .12 + .08 * Math.Max(0, rank)).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The bands that can be drawn, each with its paint.</summary>
    internal static List<GaugeBandPaint> Paints(IReadOnlyList<GaugeRange>? ranges)
    {
        var paints = new List<GaugeBandPaint>();
        if (ranges is null) return paints;
        int rank = 0;
        foreach (var range in ranges)
        {
            if (!Drawable(range)) continue;
            paints.Add(Unpainted(range!) ? new(range!, null, FallbackOpacity(rank++)) : new(range!, range!.Color, null));
        }
        return paints;
    }

    /// <summary>The last labeled band that holds the value, both ends included.</summary>
    internal static GaugeRange? At(IReadOnlyList<GaugeRange>? ranges, double value)
    {
        if (ranges is null || double.IsNaN(value)) return null;
        for (int i = ranges.Count - 1; i >= 0; i--)
        {
            var range = ranges[i];
            if (Drawable(range) && value >= range!.From && value <= range.To && !string.IsNullOrWhiteSpace(range.Label)) return range;
        }
        return null;
    }
}
