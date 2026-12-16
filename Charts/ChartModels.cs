using System.Globalization;

namespace Fx.ControlKit.Charts;

public class ChartSeries
{
    public string Name { get; set; } = "";
    public string? Color { get; set; }
    public ChartType Type { get; set; } = ChartType.Bar;
    public List<ChartDataPoint> DataPoints { get; set; } = new();

    public ChartSeries() { }
    public ChartSeries(string name, ChartType type, IEnumerable<ChartDataPoint>? points = null, string? color = null)
    {
        Name = name;
        Type = type;
        Color = color;
        if (points != null)
            DataPoints.AddRange(points);
    }
}

public class ChartDataPoint
{
    public string Label { get; set; } = "";
    public double Value { get; set; }
    /// <summary>Marks a missing reading: nothing is drawn, and lines break at the gap.</summary>
    public bool IsEmpty { get; set; }
    /// <summary>Waterfall types: draws a bar from zero to the running total. As the first point, it starts the total at its
    /// <see cref="Value"/>.</summary>
    public bool IsTotal { get; set; }
    public double? Value2 { get; set; } // bubble size, bullet target, end of a range, or high
    public double? Value3 { get; set; } // first quartile, or low
    public double? Value4 { get; set; } // third quartile, or close
    public double? Value5 { get; set; } // median
    public string? Color { get; set; }
    public string? Category { get; set; } // treemap group, Sankey target or bubble title
    public DateTime? DateValue { get; set; } // read by StockChartControl

    /// <summary><see cref="ChartType.Histogram"/>: left edge of the bin.</summary>
    public double? BinStart { get; set; }

    /// <summary><see cref="ChartType.Histogram"/>: right edge of the bin.</summary>
    public double? BinEnd { get; set; }

    /// <summary><see cref="ChartType.BoxPlot"/>: values beyond the whiskers, drawn as dots.</summary>
    public IReadOnlyList<double>? Outliers { get; set; }

    /// <summary><see cref="ChartType.BoxPlot"/>: the mean, drawn as a diamond.</summary>
    public double? Mean { get; set; }

    // Financial points
    public double Open => Value;
    public double High => Value2 ?? Value;
    public double Low => Value3 ?? Value;
    public double Close => Value4 ?? Value;

    // Bullet points
    /// <summary>The actual of a <see cref="ChartType.Bullet"/> point.</summary>
    public double Actual => Value;
    /// <summary>The target of a <see cref="ChartType.Bullet"/> point, or the actual when there is none.</summary>
    public double Target => Value2 ?? Value;

    // Sankey flows
    public string Source => Label;
    public string Destination => Category ?? "";

    public ChartDataPoint() { }
    public ChartDataPoint(string label, double value, string? color = null)
    {
        Label = label;
        Value = value;
        Color = color;
    }

    public static ChartDataPoint Financial(string label, double open, double high, double low, double close, DateTime? date = null)
    {
        return new ChartDataPoint
        {
            Label = label,
            Value = open,
            Value2 = high,
            Value3 = low,
            Value4 = close,
            DateValue = date
        };
    }

    /// <summary>Creates a <see cref="ChartType.Bullet"/> point from an actual and a target. <paramref name="category"/> is stored but not
    /// drawn.</summary>
    public static ChartDataPoint Bullet(string label, double actual, double target, string? category = null)
    {
        return new ChartDataPoint
        {
            Label = label,
            Value = actual,
            Value2 = target,
            Category = category
        };
    }

    /// <summary>Creates a point for the range types from its two ends.</summary> <param name="label">The category name.</param>
    /// <param name="min">The low end or the start.</param> <param name="max">The high end or the end.</param> <param name="color">Color of
    /// this point. Null takes the series color.</param>
    public static ChartDataPoint Range(string label, double min, double max, string? color = null)
    {
        return new ChartDataPoint
        {
            Label = label,
            Value = min,
            Value2 = max,
            Color = color
        };
    }

    /// <summary>Creates one flow of a <see cref="ChartType.Sankey"/>. Equal names are one node, so in an origin and destination table give
    /// the two sides different names.</summary> <param name="source">The node the flow leaves.</param> <param name="target">The node the
    /// flow enters.</param> <param name="flow">The amount, above zero.</param> <param name="color">Color of this flow. Null follows
    /// <see cref="ChartFlowOptions.LinkColor"/>.</param>
    public static ChartDataPoint Sankey(string source, string target, double flow, string? color = null)
    {
        return new ChartDataPoint
        {
            Label = source,
            Category = target,
            Value = flow,
            Color = color
        };
    }

    private const int MaxBins = 1000;

    /// <summary>Counts raw values into equal-width bins for a <see cref="ChartType.Histogram"/>, one point per bin. A bin holds its left
    /// edge and not its right one.</summary> <param name="values">The raw values. NaN and infinity are skipped.</param>
    /// <param name="binWidth">Width of every bin, above zero.</param> <param name="start">First edge; lower values are not counted. Null
    /// starts at the multiple of <paramref name="binWidth"/> at or below the smallest value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A width or start that is not valid, or more than 1,000 bins.</exception>
    public static List<ChartDataPoint> Bins(IEnumerable<double> values, double binWidth, double? start = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (!double.IsFinite(binWidth) || binWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(binWidth), binWidth, "The bin width must be a finite number above zero.");
        if (start is { } given && !double.IsFinite(given))
            throw new ArgumentOutOfRangeException(nameof(start), given, "The first edge must be a finite number.");
        var finite = values.Where(double.IsFinite).ToArray();
        var bins = new List<ChartDataPoint>();
        if (finite.Length == 0) return bins;
        double min = finite.Min(), max = finite.Max();
        // 1e-9: 2.8 / 0.1 is 27.999999999999996, which would add an empty first bin.
        double first = start ?? Math.Floor(min / binWidth + 1e-9) * binWidth;
        // Edges are rounded, so steps of 0.1 do not drift to 0.30000000000000004.
        int? decimals = Decimals(binWidth) is { } dw && Decimals(first) is { } df ? Math.Max(dw, df) : null;
        double Edge(long k) { var e = first + k * binWidth; return (decimals is { } d ? Math.Round(e, d) : e) + 0.0; }
        first = Edge(0);
        var counted = start is null ? finite : finite.Where(v => v >= first - binWidth * 1e-9).ToArray();
        if (counted.Length == 0) return bins;
        double span = (max - first) / binWidth;
        if (!double.IsFinite(span) || span > MaxBins + 1)
            throw new ArgumentOutOfRangeException(nameof(binWidth), binWidth,
                $"Bins {binWidth.ToString(CultureInfo.InvariantCulture)} wide from {first.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)} would need more than {MaxBins:N0} bins; use a wider bin.");
        // Bins are half-open: a largest value on an edge opens one more bin.
        long count = Math.Max(1, (long)Math.Ceiling(span - 1e-9));
        while (count > 1 && Edge(count - 1) > max) count--;
        while (Edge(count) <= max) count++;
        if (count > MaxBins)
            throw new ArgumentOutOfRangeException(nameof(binWidth), binWidth,
                $"Bins {binWidth.ToString(CultureInfo.InvariantCulture)} wide from {first.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)} would need {count:N0} bins, more than {MaxBins:N0}; use a wider bin.");
        var counts = new long[count];
        foreach (var v in counted)
        {
            var guess = Math.Floor((v - first) / binWidth);
            long i = (long)Math.Clamp(double.IsFinite(guess) ? guess : 0, 0, count - 1);
            while (i + 1 < count && v >= Edge(i + 1)) i++;
            while (i > 0 && v < Edge(i)) i--;
            counts[i]++;
        }
        for (long k = 0; k < count; k++)
        {
            double a = Edge(k), b = Edge(k + 1);
            bins.Add(new ChartDataPoint { Label = BinNumber(a) + "–" + BinNumber(b), Value = counts[k], BinStart = a, BinEnd = b });
        }
        return bins;
    }

    /// <summary>A bin edge in the current culture, without trailing zeros.</summary>
    internal static string BinNumber(double value) => (value + 0.0).ToString("#,0.###############", CultureInfo.CurrentCulture);

    /// <summary>The fewest decimals that write x, or null when 15 are not enough.</summary>
    private static int? Decimals(double x)
    {
        for (int d = 0; d <= 15; d++)
            if (Math.Abs(Math.Round(x, d) - x) <= Math.Abs(x) * 1e-12) return d;
        return null;
    }

    /// <summary>Summarizes raw values into one box: quartiles, whiskers, outliers and mean. Quartiles are interpolated as in Excel's
    /// QUARTILE.INC, and whiskers end at the last value within 1.5 times the box height.</summary> <param name="label">The category
    /// name.</param> <param name="values">The raw values. NaN and infinity are skipped; with none left the point is empty.</param>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is null.</exception>
    public static ChartDataPoint BoxPlot(string label, IEnumerable<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var sorted = values.Where(double.IsFinite).ToArray();
        if (sorted.Length == 0) return new ChartDataPoint { Label = label ?? "", IsEmpty = true };
        Array.Sort(sorted);
        double q1 = Quantile(sorted, 0.25), median = Quantile(sorted, 0.5), q3 = Quantile(sorted, 0.75);
        double iqr = q3 - q1, lowFence = q1 - 1.5 * iqr, highFence = q3 + 1.5 * iqr;
        // A running mean. Dividing first keeps very large values from overflowing.
        double mean = 0;
        for (int k = 0; k < sorted.Length; k++) mean += sorted[k] / (k + 1) - mean / (k + 1);
        return new ChartDataPoint
        {
            Label = label ?? "",
            Value = Math.Min(sorted.First(v => v >= lowFence), q1),
            Value2 = Math.Max(sorted.Last(v => v <= highFence), q3),
            Value3 = q1,
            Value4 = q3,
            Value5 = median,
            Outliers = sorted.Where(v => v < lowFence || v > highFence).ToArray(),
            Mean = mean,
        };
    }

    /// <summary>Linear interpolation (Hyndman and Fan type 7).</summary>
    private static double Quantile(double[] sorted, double p)
    {
        double h = (sorted.Length - 1) * p;
        int lo = (int)Math.Floor(h);
        if (lo >= sorted.Length - 1) return sorted[^1];
        double f = h - lo, a = sorted[lo], b = sorted[lo + 1], gap = b - a;
        return double.IsFinite(gap) ? a + f * gap : a * (1 - f) + b * f;
    }
}

public class ChartAxis
{
    /// <summary>Title of the axis. On types that draw rows, the value axis title sits under the plot.</summary>
    public string? Title { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public string? Format { get; set; }
    public bool ShowGridLines { get; set; } = true;
    public int? TickCount { get; set; }
    /// <summary>Leaves out category names that would overlap. Names that fit on two lines are wrapped first.</summary>
    public bool AutoSkipLabels { get; set; } = true;
    /// <summary>Smallest gap between category names, in px. On screen names keep at least 5 px, so a smaller value acts only with
    /// <see cref="TickCount"/> set.</summary>
    public double MinimumLabelGap { get; set; } = 4;

    /// <summary>Function that rewrites each axis label on screen. Null keeps the text, and an empty string hides the label.</summary>
    public Func<ChartLabelContext, string?>? LabelFormatter { get; set; }

    /// <summary>Exact step between value ticks, ahead of <see cref="TickCount"/>. Ignored when it would give more than 64 ticks.</summary>
    public double? TickInterval { get; set; }
}

/// <summary>What a label stands for.</summary>
public enum ChartLabelKind
{
    /// <summary>A value axis tick.</summary>
    Tick,
    /// <summary>A category name.</summary>
    Category,
    /// <summary>A value written on a mark.</summary>
    Value,
    /// <summary>The low end of a range or of a dot plot row.</summary>
    Low,
    /// <summary>The high end of a range or of a dot plot row.</summary>
    High,
    /// <summary>A total, such as a stack's or the donut's.</summary>
    Total,
    /// <summary>A number in a legend.</summary>
    Legend,
    /// <summary>A number in the tooltip card.</summary>
    Tooltip,
    /// <summary>A percentage the chart computed. <see cref="ChartLabelContext.Value"/> is in percent.</summary>
    Share
}

/// <summary>What <see cref="ChartAxis.LabelFormatter"/> and ChartControl.ValueFormatter know about the label being written.</summary>
public sealed class ChartLabelContext
{
    /// <summary>What the label stands for.</summary>
    public ChartLabelKind Kind { get; init; }

    /// <summary>The number behind the label, or NaN for a category name.</summary>
    public double Value { get; init; }

    /// <summary>The text the chart would write.</summary>
    public string Text { get; init; } = "";

    /// <summary>Position of the label among its ticks, names or points. -1 when no single point owns it.</summary>
    public int Index { get; init; }

    /// <summary>How many items <see cref="Index"/> runs over, or 0 for a tooltip number.</summary>
    public int Count { get; init; }

    /// <summary>The point behind the label, or null when there is no single one.</summary>
    public ChartDataPoint? Point { get; init; }

    /// <summary>The series behind the label, or null when there is none.</summary>
    public ChartSeries? Series { get; init; }
}

/// <summary>Layout and colors of a <see cref="ChartType.Sankey"/>.</summary>
public sealed class ChartFlowOptions
{
    /// <summary>How the nodes are placed in columns.</summary>
    public FlowNodeAlignment Alignment { get; set; } = FlowNodeAlignment.Justify;

    /// <summary>Order of the nodes within each column.</summary>
    public FlowNodeOrder Order { get; set; } = FlowNodeOrder.Auto;

    /// <summary>How the flows are colored. A flow's own color wins.</summary>
    public FlowLinkColor LinkColor { get; set; } = FlowLinkColor.Source;

    /// <summary>Label, color or column for single nodes, matched by name.</summary>
    public IReadOnlyList<ChartFlowNode>? Nodes { get; set; }

    /// <summary>Narrowest a flow is drawn, in px, up to 40.</summary>
    public double MinLinkWidth { get; set; } = 1;
}

/// <summary>Overrides for one node of a <see cref="ChartType.Sankey"/>.</summary>
public sealed class ChartFlowNode
{
    /// <summary>The node's name as the flows give it. Case matters.</summary>
    public required string Name { get; init; }

    /// <summary>Text shown instead of <see cref="Name"/>.</summary>
    public string? Label { get; init; }

    /// <summary>Fill color of the node. Null takes the next palette color.</summary>
    public string? Color { get; init; }

    /// <summary>Column to place the node in, 0 the leftmost. A flow that then runs back ends in a second node of the same name.</summary>
    public int? Column { get; init; }
}

public class ChartLegend
{
    public bool Visible { get; set; } = true;

    /// <summary>Side of the drawing the legend sits on. Funnel, pyramid and heatmap take only the top or the bottom.</summary>
    public LegendPosition Position { get; set; } = LegendPosition.Bottom;
}

public enum LegendPosition { Top, Bottom, Left, Right }

/// <summary>One row of the tooltip card: a name and a formatted value.</summary>
public sealed record ChartTooltipField(string Name, string Value);

/// <summary>What the tooltip knows about the mark under the pointer. TooltipFormatter, TooltipTemplate and PointHover receive it.</summary>
public sealed class ChartTooltipContext
{
    public ChartType Type { get; init; }
    /// <summary>The mark's series. Empty for a Sankey node.</summary>
    public ChartSeries Series { get; init; } = new();
    /// <summary>Position of <see cref="Series"/>, or -1 for a Sankey node.</summary>
    public int SeriesIndex { get; init; }
    /// <summary>The mark's point. For the "Other" slice, a new point with the sum of its parts.</summary>
    public ChartDataPoint Point { get; init; } = new();
    /// <summary>Position of the point in its series, or -1 when no single point stands for the mark.</summary>
    public int PointIndex { get; init; }
    /// <summary>First line of the tooltip card.</summary>
    public string Title { get; init; } = "";
    public string Label { get; init; } = "";
    /// <summary>The mark's main number. NaN for a missing heatmap cell, and the high end of a range.</summary>
    public double Value { get; init; }
    /// <summary>Fill color of the mark.</summary>
    public string Color { get; init; } = "";
    /// <summary>The mark's share in percent, or null where the chart has no share for it.</summary>
    public double? Percentage { get; init; }
    public string? SeriesName => string.IsNullOrEmpty(Series.Name) ? null : Series.Name;
    /// <summary>The default card's rows, already formatted.</summary>
    public IReadOnlyList<ChartTooltipField> Fields { get; init; } = Array.Empty<ChartTooltipField>();
    /// <summary>What {category} writes in a TooltipFormat when it is not the point's Category, such as a Sankey target as drawn.</summary>
    internal string? CategoryText { get; init; }
}
