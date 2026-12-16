namespace Fx.ControlKit.Charts;

/// <summary>Splits a <see cref="ChartType.Scatter"/> or <see cref="ChartType.Bubble"/> plot into four captioned quadrants.</summary>
public sealed class ChartQuadrantOverlay
{
    /// <summary>X value of the vertical line. No line is drawn when it lies outside the axis.</summary>
    public double ReferenceX { get; init; }

    /// <summary>Y value of the horizontal line. No line is drawn when it lies outside the axis.</summary>
    public double ReferenceY { get; init; }

    /// <summary>Caption in the top right corner. Empty draws none.</summary>
    public string TopRightLabel { get; init; } = "Core Drivers";

    /// <summary>Caption in the top left corner. Empty draws none.</summary>
    public string TopLeftLabel { get; init; } = "Power Niche";

    /// <summary>Caption in the bottom right corner. Empty draws none.</summary>
    public string BottomRightLabel { get; init; } = "Broad Utility";

    /// <summary>Caption in the bottom left corner. Empty draws none.</summary>
    public string BottomLeftLabel { get; init; } = "Dormant / Low";

    /// <summary>Color of the two lines.</summary>
    public string LineColor { get; init; } = "#64748b";

    /// <summary>Color of the captions.</summary>
    public string LabelColor { get; init; } = "#475569";

    /// <summary>Writes each point's Category beside it, where it fits.</summary>
    public bool ShowPointCaptions { get; init; }
}

/// <summary>One step of a <see cref="FunnelControl"/>.</summary>
public sealed class FunnelStepItem
{
    public string Key { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;

    /// <summary>The number that reached this step. Values below zero count as zero.</summary>
    public double Count { get; init; }

    /// <summary>Median time from the step before, in seconds. Shown when FunnelControl.ShowStepDuration is on.</summary>
    public double? MedianSecondsFromPrevious { get; init; }
    public string? Subtitle { get; init; }
    public string? Color { get; init; }

    public FunnelStepItem() { }

    public FunnelStepItem(string label, double count, double? medianSecondsFromPrevious = null, string? subtitle = null, string? color = null, string? key = null)
    {
        Key = key ?? label;
        Label = label;
        Count = count;
        MedianSecondsFromPrevious = medianSecondsFromPrevious;
        Subtitle = subtitle;
        Color = color;
    }
}

/// <summary>Raised when a step or its drop-off button in <see cref="FunnelControl"/> is selected.</summary>
/// <param name="StepIndex">Position of the step, from 0.</param> <param name="Step">The step.</param>
/// <param name="OverallConversionPercent">Its count in percent of the first step.</param> <param name="StepConversionPercent">Its count in
/// percent of the step before.</param> <param name="DropOffCount">How many were lost since the step before.</param>
/// <param name="DropOffPercent">The loss in percent of the step before.</param> <param name="IsDropOffClick">True when the drop-off button
/// was used.</param>
public sealed record FunnelStepClickArgs(
    int StepIndex,
    FunnelStepItem Step,
    double OverallConversionPercent,
    double StepConversionPercent,
    double DropOffCount,
    double DropOffPercent,
    bool IsDropOffClick);

/// <summary>The rates of <see cref="FunnelControl"/> and of the funnel and pyramid chart types. A rate can pass 100%, and is null when its
/// base is not above zero.</summary>
internal static class FunnelRates
{
    /// <summary>Multiplies first, so a whole percentage stays exact, unless that overflows.</summary>
    internal static double Percent(double value, double basis) => double.IsFinite(value * 100) ? value * 100 / basis : value / basis * 100;

    internal static double? Of(double value, double basis) => basis > 0 ? Percent(value, basis) : null;

    internal static double? OfFirst(IReadOnlyList<double> counts, int i) => Of(counts[i], counts[0]);

    /// <summary>100 for the first stage.</summary>
    internal static double? OfPrevious(IReadOnlyList<double> counts, int i) =>
        i == 0 ? (counts[0] > 0 ? 100 : null) : Of(counts[i], counts[i - 1]);

    /// <summary>The count lost since the stage before, never below 0.</summary>
    internal static double Drop(IReadOnlyList<double> counts, int i) => i == 0 ? 0 : Math.Max(0, counts[i - 1] - counts[i]);

    internal static double? DropOf(IReadOnlyList<double> counts, int i) => i == 0 ? null : Of(Drop(counts, i), counts[i - 1]);
}

/// <summary>A stage node of <see cref="PathFlowControl"/>.</summary>
public sealed class PathFlowNode
{
    public required string Id { get; init; }
    public required int Stage { get; init; }
    public required string Label { get; init; }
    public double Value { get; set; }
    public bool IsDropOff { get; init; }
    public bool IsLoop { get; init; }
    public string? Color { get; init; }
}

/// <summary>A flow between two <see cref="PathFlowNode"/> items in neighboring stages.</summary>
public sealed class PathFlowLink
{
    public required string SourceId { get; init; }
    public required string TargetId { get; init; }
    public required double Value { get; init; }
    public bool IsLoop { get; init; }
    public string? Color { get; init; }
}

/// <summary>One cohort row of <see cref="CohortMatrixControl"/>.</summary>
public sealed class CohortMatrixRow
{
    public required string CohortLabel { get; init; }
    public required int CohortSize { get; init; }
    public required IReadOnlyList<int> ActiveCounts { get; init; }
    public string? Subtitle { get; init; }
}

/// <summary>Raised when a cell of <see cref="CohortMatrixControl"/> is clicked.</summary>
public sealed record CohortCellClickArgs(
    int RowIndex,
    int PeriodIndex,
    CohortMatrixRow Row,
    int ActiveCount,
    double RetentionPercent);
