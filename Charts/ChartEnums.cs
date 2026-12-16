namespace Fx.ControlKit.Charts;

public enum ChartType
{
    // Comparison
    Bar, HorizontalBar, GroupedBar, StackedBar, StackedBar100,
    // Trend over time
    Surface,
    /// <summary>Lines through the points of each series, spaced evenly whatever their dates. An empty point leaves a gap.</summary>
    Line,
    /// <summary>The same as <see cref="Line"/>.</summary>
    MultiLine,
    /// <summary>A line drawn as a smooth curve through the points, never beyond the two it joins.</summary>
    Spline,
    /// <summary>A line in steps: each value holds until the next point.</summary>
    StepLine,
    /// <summary>A line with the space down to zero filled.</summary>
    Area,
    /// <summary>Filled areas stacked in list order. Negative values stack down from zero.</summary>
    StackedArea,
    /// <summary>A small line without axes, for a table cell or a sentence. Draws the first series only.</summary>
    Sparkline,
    // Part-to-whole
    /// <summary>Slices that show each part's share of a total, clockwise from the top in data order. Values at or below zero are left
    /// out.</summary>
    Pie,
    /// <summary>A pie with a hole that shows the total.</summary>
    Donut,
    /// <summary>Rectangles sized by value. Points with a <see cref="ChartDataPoint.Category"/> are grouped into blocks.</summary>
    Treemap,
    /// <summary>Bands from the top down, for stages that shrink at each step. Labels give the share of the first stage.</summary>
    Funnel,
    /// <summary>Bands from the bottom up, for levels that build on one another. Labels give the share of the total.</summary>
    Pyramid,
    Sunburst,
    // Distribution
    Histogram, BoxPlot,
    // Correlation
    Scatter, Bubble, Heatmap,
    // Ranking
    /// <summary>A dot per value on a shared axis, one row per category. The axis need not start at zero.</summary>
    DotPlot,
    // Multivariate
    Radar,
    // Single value and gauges
    Gauge, KpiCard, LinearGauge, ArcGauge, RadialGauge,
    /// <summary>A bar for the actual (<see cref="ChartDataPoint.Value"/>), a mark for the target (<see cref="ChartDataPoint.Value2"/>) and
    /// bands from <see cref="ChartControl.GaugeRanges"/> behind them.</summary>
    Bullet,
    // Financial
    Candlestick, Ohlc, HighLow,
    // Ranges
    /// <summary>Horizontal bars from a low to a high value, one row per category. Strings and print draw columns.</summary>
    RangeBar,
    /// <summary>Vertical columns from a low to a high value.</summary>
    RangeColumn,
    /// <summary>A band between a low and a high value per series. A series without <see cref="ChartDataPoint.Value2"/> is a line. Strings
    /// and print draw columns.</summary>
    RangeArea,
    // Flow and project
    /// <summary>Flows between nodes, each as wide as its amount. Nodes with the same name are one node, and a flow that returns to an
    /// earlier node ends in a second copy of it.</summary>
    Sankey,
    Gantt,
    // Statistical
    Waterfall, Pareto,
    // Combination
    ComboBarLine,
    // Added last, so the values above keep their numbers
    /// <summary>A waterfall in rows, for long step names. Strings and print draw columns.</summary>
    HorizontalWaterfall
}

/// <summary>The dots of a <see cref="ChartType.Sparkline"/>. The values combine, such as <c>Last | Min</c>.</summary>
[Flags]
public enum SparklineMarkers
{
    /// <summary>No dots.</summary>
    None = 0,
    /// <summary>A filled dot on the last value.</summary>
    Last = 1,
    /// <summary>A ring on the lowest value.</summary>
    Min = 2,
    /// <summary>A ring on the highest value.</summary>
    Max = 4
}

/// <summary>What each part's percentage is measured against.</summary>
public enum ChartShareBase
{
    /// <summary>No percentage: labels give the value.</summary>
    None,
    /// <summary>The total of the parts drawn. Default of all types but the funnel.</summary>
    Total,
    /// <summary>The first stage, a conversion rate. Default of <see cref="ChartType.Funnel"/>. Types without stages read it as
    /// <see cref="Total"/>.</summary>
    First,
    /// <summary>The stage before, a step rate. Types without stages read it as <see cref="Total"/>.</summary>
    Previous
}

/// <summary>What shows a stage's value on a <see cref="ChartType.Funnel"/> or <see cref="ChartType.Pyramid"/>.</summary>
public enum ChartStageSizing
{
    /// <summary>Rows of equal height, each band as wide as its value.</summary>
    Width,
    /// <summary>One straight outline, each band as tall as its share of the total.</summary>
    Height,
    /// <summary>One triangle, each band's area its share of the total.</summary>
    Area
}

/// <summary>How the nodes of a <see cref="ChartType.Sankey"/> are placed in columns.</summary>
public enum FlowNodeAlignment
{
    /// <summary>Columns by distance from the start, with end nodes in the last column.</summary>
    Justify,
    /// <summary>Columns by distance from the start.</summary>
    Left,
    /// <summary>Columns by distance from the end.</summary>
    Right,
    /// <summary>As <see cref="Left"/>, with start nodes moved next to their targets.</summary>
    Center
}

/// <summary>Order of the nodes within each column of a <see cref="ChartType.Sankey"/>.</summary>
public enum FlowNodeOrder
{
    /// <summary>Reorders the nodes to reduce crossing flows.</summary>
    Auto,
    /// <summary>Keeps the order in which the nodes first appear in the data.</summary>
    Data,
    /// <summary>Largest node first.</summary>
    Descending
}

/// <summary>How the flows of a <see cref="ChartType.Sankey"/> are colored. A flow's own color wins.</summary>
public enum FlowLinkColor
{
    /// <summary>Each flow takes its source node's color.</summary>
    Source,
    /// <summary>Each flow takes its target node's color.</summary>
    Target,
    /// <summary>Each flow blends from its source color to its target color.</summary>
    Gradient,
    /// <summary>Each flow takes its series color.</summary>
    Static
}

/// <summary>How a chart's marks are reached from the keyboard. Escape closes the open card.</summary>
public enum ChartKeyboard
{
    /// <summary>No mark is a Tab stop.</summary>
    None,
    /// <summary>Every mark is a Tab stop, for small charts.</summary>
    Marks,
    /// <summary>The chart is one Tab stop, and the Left and Right keys move between its marks.</summary>
    Arrows,
}

/// <summary>Whether a chart also writes its values as an HTML table.</summary>
public enum ChartDataTable
{
    /// <summary>No table.</summary>
    None,
    /// <summary>A table for screen readers only.</summary>
    Hidden,
    /// <summary>A table in a disclosure that anyone can open. Report plots and sparklines write it as <see cref="Hidden"/>.</summary>
    Details,
}
