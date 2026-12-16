using System.Globalization;

namespace Fx.ControlKit.Charts;

/// <summary>Options of <see cref="ChartSvg.Markup(ChartType, IReadOnlyList{ChartSeries}, ChartMarkupOptions)"/>: the
/// <see cref="ChartControl"/> parameters that string markup reads, by the same names. Null leaves a parameter unset.</summary>
public sealed record ChartMarkupOptions
{
    // With the defaults of the six-argument overload

    /// <summary>See <see cref="ChartControl.Title"/>.</summary>
    public string? Title { get; init; }

    /// <summary>See <see cref="ChartLegend.Visible"/>.</summary>
    public bool ShowLegend { get; init; } = true;

    /// <summary>See <see cref="ChartControl.Width"/>.</summary>
    public string? Width { get; init; } = "100%";

    /// <summary>See <see cref="ChartControl.Height"/>.</summary>
    public string? Height { get; init; } = "300px";

    // Unset by default

    /// <summary>See <see cref="ChartControl.CssClass"/>.</summary>
    public string? CssClass { get; init; }

    /// <summary>See <see cref="ChartControl.ColorPalette"/>.</summary>
    public string[]? ColorPalette { get; init; }

    /// <summary>See <see cref="ChartControl.ColorScale"/>.</summary>
    public string[]? ColorScale { get; init; }

    /// <summary>See <see cref="ChartControl.XAxis"/>.</summary>
    public ChartAxis? XAxis { get; init; }

    /// <summary>See <see cref="ChartControl.YAxis"/>.</summary>
    public ChartAxis? YAxis { get; init; }

    /// <summary>See <see cref="ChartControl.ShowAxisLabels"/>.</summary>
    public bool? ShowAxisLabels { get; init; }

    /// <summary>Number format of the gauge types and of prices in a data table.</summary>
    public string? ValueFormat { get; init; }

    /// <summary>Number format of the data table. See <see cref="ChartControl.TooltipValueFormat"/>.</summary>
    public string? TooltipValueFormat { get; init; }

    /// <summary>What the share column of a data table is measured against. See <see cref="ChartControl.ShareBase"/>.</summary>
    public ChartShareBase? ShareBase { get; init; }

    /// <summary>See <see cref="ChartControl.ColorBarsByCategory"/>.</summary>
    public bool? ColorBarsByCategory { get; init; }

    /// <summary>See <see cref="ChartControl.UpColor"/>.</summary>
    public string? UpColor { get; init; }

    /// <summary>See <see cref="ChartControl.DownColor"/>.</summary>
    public string? DownColor { get; init; }

    /// <summary>See <see cref="ChartControl.TotalColor"/>.</summary>
    public string? TotalColor { get; init; }

    /// <summary>See <see cref="ChartControl.InnerRadius"/>.</summary>
    public double? InnerRadius { get; init; }

    /// <summary>Header of a bubble data table's size column. See <see cref="ChartControl.SizeLabel"/>.</summary>
    public string? SizeLabel { get; init; }

    /// <summary>See <see cref="ChartControl.Quadrant"/>.</summary>
    public ChartQuadrantOverlay? Quadrant { get; init; }

    /// <summary>See <see cref="ChartControl.GaugeValue"/>.</summary>
    public double? GaugeValue { get; init; }

    /// <summary>See <see cref="ChartControl.GaugeMin"/>.</summary>
    public double? GaugeMin { get; init; }

    /// <summary>See <see cref="ChartControl.GaugeMax"/>.</summary>
    public double? GaugeMax { get; init; }

    /// <summary>See <see cref="ChartControl.GaugeRanges"/>. On a Bullet only the data table reads them.</summary>
    public IReadOnlyList<GaugeRange>? GaugeRanges { get; init; }

    /// <summary>See <see cref="ChartControl.GaugePointers"/>.</summary>
    public IReadOnlyList<GaugePointer>? GaugePointers { get; init; }

    /// <summary>See <see cref="ChartControl.GaugeCircular"/>.</summary>
    public bool? GaugeCircular { get; init; }

    /// <summary>See <see cref="ChartControl.GaugeTickCount"/>.</summary>
    public int? GaugeTickCount { get; init; }

    /// <summary>See <see cref="ChartControl.GaugeMinorTickCount"/>.</summary>
    public int? GaugeMinorTickCount { get; init; }

    /// <summary>See <see cref="ChartControl.GaugeShowValue"/>.</summary>
    public bool? GaugeShowValue { get; init; }

    /// <summary>See <see cref="ChartControl.GaugeLabelFormat"/>.</summary>
    public string? GaugeLabelFormat { get; init; }

    /// <summary>See <see cref="ChartControl.KpiValue"/>.</summary>
    public string? KpiValue { get; init; }

    /// <summary>See <see cref="ChartControl.KpiLabel"/>.</summary>
    public string? KpiLabel { get; init; }

    /// <summary>See <see cref="ChartControl.KpiTrend"/>.</summary>
    public string? KpiTrend { get; init; }

    /// <summary>See <see cref="ChartControl.Words"/>.</summary>
    public ChartWords? Words { get; init; }

    /// <summary>Culture of the gauge types' numbers and of the data table. Other drawings keep their own.</summary>
    public CultureInfo? Culture { get; init; }

    /// <summary>See <see cref="ChartControl.DataTable"/>.</summary>
    public ChartDataTable? DataTable { get; init; }

    /// <summary>Adds every member that is set, under its ChartControl parameter's name.</summary>
    internal void AddTo(Dictionary<string, object?> parameters)
    {
        void Set(string name, object? value)
        {
            if (value is not null) parameters[name] = value;
        }

        Set(nameof(ChartControl.CssClass), CssClass);
        Set(nameof(ChartControl.ColorPalette), ColorPalette);
        Set(nameof(ChartControl.ColorScale), ColorScale);
        Set(nameof(ChartControl.XAxis), XAxis);
        Set(nameof(ChartControl.YAxis), YAxis);
        Set(nameof(ChartControl.ShowAxisLabels), ShowAxisLabels);
        Set(nameof(ChartControl.ValueFormat), ValueFormat);
        Set(nameof(ChartControl.TooltipValueFormat), TooltipValueFormat);
        Set(nameof(ChartControl.ShareBase), ShareBase);
        Set(nameof(ChartControl.ColorBarsByCategory), ColorBarsByCategory);
        Set(nameof(ChartControl.UpColor), UpColor);
        Set(nameof(ChartControl.DownColor), DownColor);
        Set(nameof(ChartControl.TotalColor), TotalColor);
        Set(nameof(ChartControl.InnerRadius), InnerRadius);
        Set(nameof(ChartControl.SizeLabel), SizeLabel);
        Set(nameof(ChartControl.Quadrant), Quadrant);
        Set(nameof(ChartControl.GaugeValue), GaugeValue);
        Set(nameof(ChartControl.GaugeMin), GaugeMin);
        Set(nameof(ChartControl.GaugeMax), GaugeMax);
        Set(nameof(ChartControl.GaugeRanges), GaugeRanges);
        Set(nameof(ChartControl.GaugePointers), GaugePointers);
        Set(nameof(ChartControl.GaugeCircular), GaugeCircular);
        Set(nameof(ChartControl.GaugeTickCount), GaugeTickCount);
        Set(nameof(ChartControl.GaugeMinorTickCount), GaugeMinorTickCount);
        Set(nameof(ChartControl.GaugeShowValue), GaugeShowValue);
        Set(nameof(ChartControl.GaugeLabelFormat), GaugeLabelFormat);
        Set(nameof(ChartControl.KpiValue), KpiValue);
        Set(nameof(ChartControl.KpiLabel), KpiLabel);
        Set(nameof(ChartControl.KpiTrend), KpiTrend);
        Set(nameof(ChartControl.Words), Words);
        Set(nameof(ChartControl.Culture), Culture);
        Set(nameof(ChartControl.DataTable), DataTable);
    }
}
