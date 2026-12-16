using System.Globalization;

namespace Fx.ControlKit.Charts;

/// <summary>The words the chart controls write themselves, such as "No data". Change some with <c>ChartWords.English with { NoData = "Ingen
/// data" }</c>; the rest stay English.</summary> <remarks>A default with {0} or {1} is a phrase: a translation keeps each slot. A phrase
/// that does not format is written in English. Sentences for screen readers that name a whole chart stay English.</remarks>
public sealed record ChartWords
{
    /// <summary>The English words, every member at its default.</summary>
    public static ChartWords English { get; } = new();

    // Every chart type

    /// <summary>The empty state, and a heatmap cell without a value.</summary>
    public string NoData { get => field ?? "No data"; init; }

    /// <summary>A card row, and the table column, for the value when there is one series.</summary>
    public string Value { get => field ?? "Value"; init; }

    /// <summary>Card row for a share of the whole.</summary>
    public string Share { get => field ?? "Share"; init; }

    /// <summary>Card row for a share of the first stage.</summary>
    public string OfFirstStage { get => field ?? "Of first stage"; init; }

    /// <summary>Phrase: share of the first stage in a browser title. {0} is the share.</summary>
    public string OfFirstStageTitle { get => field ?? "{0} of first stage"; init; }

    /// <summary>After the stage count in a funnel's accessible name.</summary>
    public string OfFirstStageSummary { get => field ?? ", share of the first stage"; init; }

    /// <summary>Card row for a share of the stage before.</summary>
    public string OfPreviousStage { get => field ?? "Of previous stage"; init; }

    /// <summary>Phrase: share of the stage before in a browser title. {0} is the share.</summary>
    public string OfPreviousStageTitle { get => field ?? "{0} of previous stage"; init; }

    /// <summary>After the stage count in the accessible name.</summary>
    public string OfPreviousStageSummary { get => field ?? ", share of the previous stage"; init; }

    /// <summary>Pyramid: card row for a share of the level below.</summary>
    public string OfLevelBelow { get => field ?? "Of level below"; init; }

    /// <summary>Phrase: share of the level below in a browser title. {0} is the share.</summary>
    public string OfLevelBelowTitle { get => field ?? "{0} of level below"; init; }

    /// <summary>After the level count in a pyramid's accessible name.</summary>
    public string OfLevelBelowSummary { get => field ?? ", share of the level below"; init; }

    /// <summary>The slice that GroupBelowPercent merges small parts into.</summary>
    public string Other { get => field ?? "Other"; init; }

    /// <summary>Card row with the number of parts in the "Other" slice.</summary>
    public string Parts { get => field ?? "Parts"; init; }

    /// <summary>Totals: waterfall, stacked area and the donut's center.</summary>
    public string Total { get => field ?? "Total"; init; }

    /// <summary>Waterfall key: rising steps.</summary>
    public string Increase { get => field ?? "Increase"; init; }

    /// <summary>Waterfall key: falling steps.</summary>
    public string Decrease { get => field ?? "Decrease"; init; }

    /// <summary>Waterfall: card row for a step's change.</summary>
    public string Change { get => field ?? "Change"; init; }

    /// <summary>Waterfall: card row for the total after a step.</summary>
    public string RunningTotal { get => field ?? "Running total"; init; }

    /// <summary>Pareto: card row for the cumulative percent.</summary>
    public string Cumulative { get => field ?? "Cumulative"; init; }

    /// <summary>Card row for the low end of a range, box or price.</summary>
    public string Low { get => field ?? "Low"; init; }

    /// <summary>Card row for the high end of a range, box or price.</summary>
    public string High { get => field ?? "High"; init; }

    /// <summary>Card row for an opening price.</summary>
    public string Open { get => field ?? "Open"; init; }

    /// <summary>Card row for a closing price.</summary>
    public string Close { get => field ?? "Close"; init; }

    /// <summary>Low end of a box or range in strings and print.</summary>
    public string Min { get => field ?? "Min"; init; }

    /// <summary>High end of a box or range in strings and print.</summary>
    public string Max { get => field ?? "Max"; init; }

    /// <summary>Box plot: first quartile.</summary>
    public string Q1 { get => field ?? "Q1"; init; }

    /// <summary>Box plot: third quartile.</summary>
    public string Q3 { get => field ?? "Q3"; init; }

    /// <summary>Box plot: median.</summary>
    public string Median { get => field ?? "Median"; init; }

    /// <summary>Box plot: median in the browser titles of strings and print.</summary>
    public string MedianShort { get => field ?? "Med"; init; }

    /// <summary>Box plot: mean.</summary>
    public string Mean { get => field ?? "Mean"; init; }

    /// <summary>Box plot: card row with the number of outliers.</summary>
    public string Outliers { get => field ?? "Outliers"; init; }

    /// <summary>Histogram: card row for a bin's count.</summary>
    public string Count { get => field ?? "Count"; init; }

    /// <summary>Scatter and bubble: card row for x when the axis has no title.</summary>
    public string X { get => field ?? "X"; init; }

    /// <summary>Scatter and bubble: card row for y when the axis has no title.</summary>
    public string Y { get => field ?? "Y"; init; }

    /// <summary>Bubble: card row for the size when SizeLabel is unset.</summary>
    public string Volume { get => field ?? "Volume"; init; }

    /// <summary>Gantt: card row for the start.</summary>
    public string Start { get => field ?? "Start"; init; }

    /// <summary>Gantt: card row for the end.</summary>
    public string End { get => field ?? "End"; init; }

    /// <summary>Bullet: card row for the actual.</summary>
    public string Actual { get => field ?? "Actual"; init; }

    /// <summary>Bullet: card row for the target.</summary>
    public string Target { get => field ?? "Target"; init; }

    /// <summary>Bullet: card row for the band that holds the actual.</summary>
    public string Band { get => field ?? "Band"; init; }

    /// <summary>Sankey: card row for a flow's amount.</summary>
    public string Flow { get => field ?? "Flow"; init; }

    /// <summary>Phrase, Sankey: card row for a flow's share of a node. {0} is the node.</summary>
    public string OfPrefix { get => field ?? "Of {0}"; init; }

    /// <summary>Sankey: card row for the flows into a node.</summary>
    public string Incoming { get => field ?? "Incoming"; init; }

    /// <summary>Sankey: card row for the flows out of a node.</summary>
    public string Outgoing { get => field ?? "Outgoing"; init; }

    /// <summary>Sankey: node name for a flow without a source.</summary>
    public string FlowSource { get => field ?? "Source"; init; }

    /// <summary>Sankey: node name for a flow without a target.</summary>
    public string FlowTarget { get => field ?? "Target"; init; }

    /// <summary>Name of the Tab stop under Keyboard Arrows when the chart has no title or name of its own.</summary>
    public string Chart { get => field ?? "Chart"; init; }

    /// <summary>Summary of the disclosure that DataTable Details writes.</summary>
    public string DataTable { get => field ?? "Data table"; init; }

    /// <summary>Data table: header of the label column when the axis has no title.</summary>
    public string Category { get => field ?? "Category"; init; }

    /// <summary>Data table: a Sankey's source column.</summary>
    public string From { get => field ?? "From"; init; }

    /// <summary>Data table: a Sankey's target column.</summary>
    public string To { get => field ?? "To"; init; }

    // FunnelControl

    /// <summary>Label before the overall rate.</summary>
    public string FunnelOverall { get => field ?? "End-to-End Conversion:"; init; }

    /// <summary>Phrase: the pill between two rows. {0} is the rate.</summary>
    public string FunnelConverted { get => field ?? "{0} converted"; init; }

    /// <summary>Phrase: tooltip of that pill. {0} and {1} are step numbers.</summary>
    public string StepConversion { get => field ?? "Step-over-step conversion from Step {0} to Step {1}"; init; }

    /// <summary>Phrase: tooltip of the duration pill. {0} and {1} are step numbers.</summary>
    public string StepMedianTime { get => field ?? "Median time between Step {0} and Step {1}"; init; }

    /// <summary>Phrase: tooltip of the drop-off button. {0} is the step's label.</summary>
    public string InspectDropOff { get => field ?? "Inspect drop-off before {0}"; init; }

    /// <summary>Phrase: the drop-off button. {0} is the count, {1} the unit, {2} the rate.</summary>
    public string FunnelDropped { get => field ?? "{0} {1} dropped ({2})"; init; }

    /// <summary>Phrase: tooltip of the drop-off strip. {0} is the count.</summary>
    public string DroppedAtStep { get => field ?? "Dropped at this step: {0}"; init; }

    /// <summary>What the counts count when UnitLabel is unset.</summary>
    public string FunnelUnit { get => field ?? "users"; init; }

    /// <summary>The empty state when EmptyMessage is unset.</summary>
    public string FunnelEmpty { get => field ?? "Define at least two funnel steps with matching telemetry events to compute conversion."; init; }

    /// <summary>A median time under one second.</summary>
    public string DurationUnderSecond { get => field ?? "<1s"; init; }

    /// <summary>Phrase: a time under a minute. {0} is seconds.</summary>
    public string DurationSeconds { get => field ?? "{0}s"; init; }

    /// <summary>Phrase: a time under an hour. {0} is minutes, {1} seconds.</summary>
    public string DurationMinutes { get => field ?? "{0}m {1}s"; init; }

    /// <summary>Phrase: a time of an hour or more. {0} is hours.</summary>
    public string DurationHours { get => field ?? "{0}h"; init; }

    // StockChartControl and GaugeControl

    /// <summary>Button that shows all the data.</summary>
    public string All { get => field ?? "All"; init; }

    /// <summary>The empty state of StockChartControl.</summary>
    public string NoFinancialData { get => field ?? "No financial data."; init; }

    /// <summary>Zoom-in button.</summary>
    public string ZoomIn { get => field ?? "Zoom in"; init; }

    /// <summary>Zoom-out button.</summary>
    public string ZoomOut { get => field ?? "Zoom out"; init; }

    /// <summary>Button that moves the range back.</summary>
    public string Earlier { get => field ?? "Earlier"; init; }

    /// <summary>Button that moves the range forward.</summary>
    public string Later { get => field ?? "Later"; init; }

    /// <summary>Accessible name of the start date picker.</summary>
    public string StartDate { get => field ?? "Stock chart start date"; init; }

    /// <summary>Accessible name of the end date picker.</summary>
    public string EndDate { get => field ?? "Stock chart end date"; init; }

    /// <summary>Accessible name of the navigator.</summary>
    public string DateRangeNavigator { get => field ?? "Date range navigator"; init; }

    /// <summary>Accessible name of the navigator's start slider.</summary>
    public string NavigatorStart { get => field ?? "Navigator start"; init; }

    /// <summary>Accessible name of the navigator's end slider.</summary>
    public string NavigatorEnd { get => field ?? "Navigator end"; init; }

    /// <summary>Accessible name of GaugeControl when AriaLabel is unset.</summary>
    public string Gauge { get => field ?? "Gauge"; init; }

    /// <summary>Fills the slots of a phrase, or of the English one when <paramref name="phrase"/> is empty or does not format.</summary>
    internal static string Fill(string? phrase, string english, CultureInfo culture, params object?[] args)
    {
        if (string.IsNullOrEmpty(phrase)) phrase = english;
        try { return string.Format(culture, phrase, args); }
        catch (FormatException) { return string.Format(culture, english, args); }
    }
}
