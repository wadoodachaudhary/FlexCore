using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Fx.ControlKit.Charts;

// The data table: the chart's values as an HTML table after the drawing. Each cell holds the text of the hover card, and is empty for a
// point that is not drawn.
public partial class ChartControl
{
    /// <summary>String markup has no stylesheet, so the hidden div carries its style inline.</summary>
    private const string DataTableHiddenStyle =
        "position:absolute;width:1px;height:1px;padding:0;margin:-1px;overflow:hidden;clip:rect(0,0,0,0);clip-path:inset(50%);white-space:nowrap;border:0";

    /// <summary>In string markup this box holds the hidden div inside the chart. It is out of flow, so a flex or grid root gets no extra
    /// gap, and the root keeps its own position.</summary>
    private const string DataTableHiddenHolderStyle = "position:absolute;width:0;height:0;overflow:hidden";

    /// <summary>Null when the drawing is empty (<see cref="_emptyNow"/>) or every cell is, so call it after the drawing. A null
    /// <paramref name="culture"/> keeps the card's: current, but invariant for Gantt numbers and treemap shares.</summary>
    internal RenderFragment? DataTableFragment(ChartDataTable mode, ChartWords? words, CultureInfo? culture)
    {
        if (mode is not (ChartDataTable.Hidden or ChartDataTable.Details)) return null;
        if (_emptyNow) return null;
        var w = words ?? ChartWords.English;
        var table = DataTableOf(w, culture);
        // A ValueFormatter may empty the cells on purpose, as on the card.
        if (table is null || table.Columns.Count == 0 || table.Rows.All(row => row.Cells.All(string.IsNullOrEmpty)) && ValueFormatter is null) return null;
        // A report box clips an opened table, and a Sparkline sits inside a line of text. Both get the hidden table.
        bool details = mode == ChartDataTable.Details && ReportPlot is null && !UseScreenSparkline, inline = StaticMarkup;
        string summary = w.DataTable;
        return builder => WriteDataTable(builder, table, details, inline, summary);
    }

    #region Data table: the model

    /// <summary>RowHead null: the one-row tables of the gauges and KpiCard have no row names.</summary>
    private sealed class DataTableModel
    {
        internal string? RowHead;
        internal readonly List<DataTableColumn> Columns = new();
        internal readonly List<DataTableRow> Rows = new();
    }

    /// <summary>GroupName is null unless the header has two rows.</summary>
    private readonly record struct DataTableColumn(int Group, string? GroupName, string Name);

    private readonly record struct DataTableRow(string Head, string[] Cells);

    /// <summary>Two header rows only where one of several groups has several columns.</summary>
    private static void AddDataTableColumns(DataTableModel table, IReadOnlyList<(string Name, string[] Columns)> groups)
    {
        bool nested = groups.Count > 1 && groups.Any(g => g.Columns.Length > 1);
        for (int g = 0; g < groups.Count; g++)
            foreach (var column in groups[g].Columns)
                table.Columns.Add(new(g, nested ? groups[g].Name : null, groups.Count > 1 && !nested ? groups[g].Name : column));
    }

    /// <summary>Null for the Sunburst type and for a chart without series.</summary>
    private DataTableModel? DataTableOf(ChartWords w, CultureInfo? culture)
    {
        var current = culture ?? CultureInfo.CurrentCulture;
        var invariant = culture ?? CultureInfo.InvariantCulture;
        if (UseLegacyMode) return LegacyTable(w);
        switch (Type)
        {
            case ChartType.Sunburst:
                return null;
            case ChartType.Gauge or ChartType.LinearGauge or ChartType.ArcGauge or ChartType.RadialGauge:
                return GaugeTable(w, current);
            case ChartType.KpiCard:
                return KpiTable(w);
        }
        if (_effectiveSeries.Count == 0) return null;
        return Type switch
        {
            ChartType.Pie or ChartType.Donut => PieTable(w),
            ChartType.Treemap => TreemapTable(w, invariant),
            ChartType.Funnel or ChartType.Pyramid => FunnelTable(w),
            ChartType.Heatmap => HeatmapTable(w),
            ChartType.Radar => RadarTable(w),
            ChartType.Scatter or ChartType.Bubble => ScatterTable(w),
            ChartType.Gantt => GanttTable(w, invariant),
            ChartType.BoxPlot => BoxTable(w, current),
            ChartType.Waterfall or ChartType.HorizontalWaterfall => WaterfallTable(w),
            ChartType.Histogram => HistogramTable(w, current),
            ChartType.Candlestick or ChartType.Ohlc or ChartType.HighLow => FinancialTable(w),
            ChartType.Sankey => SankeyTable(w),
            ChartType.Bullet => BulletTable(w),
            ChartType.RangeBar or ChartType.RangeColumn or ChartType.RangeArea => RangeTable(w),
            ChartType.Pareto => ParetoTable(w, current),
            ChartType.StackedBar100 => Stack100Table(w),
            ChartType.Sparkline => ValuesTable(w, 1, lineLayout: false),
            // Other outputs draw it unstacked, so they get no Total column.
            ChartType.StackedArea when UseScreenLines && _effectiveSeries.Count > 1 => StackedAreaTable(w),
            ChartType.Line or ChartType.MultiLine or ChartType.Spline or ChartType.StepLine or ChartType.Area or ChartType.StackedArea
                => ValuesTable(w, _effectiveSeries.Count, lineLayout: true),
            _ => ValuesTable(w, _effectiveSeries.Count, lineLayout: false),
        };
    }

    private static string CategoryHead(ChartAxis? axis, ChartWords w) => string.IsNullOrWhiteSpace(axis?.Title) ? w.Category : axis!.Title!;

    private static string SeriesHead(ChartSeries series, ChartWords w) => string.IsNullOrEmpty(series.Name) ? w.Value : series.Name;

    /// <summary>Null past the end of the series.</summary>
    private ChartDataPoint? PointAt(int si, int i) =>
        si < _effectiveSeries.Count && i >= 0 && i < _effectiveSeries[si].DataPoints.Count ? _effectiveSeries[si].DataPoints[i] : null;

    private static bool ValueDrawn(ChartDataPoint? point) => point is { IsEmpty: false } && double.IsFinite(point.Value);

    private string ValueCell(ChartDataPoint? point) => ValueDrawn(point) ? Fmt(point!.Value) : "";

    /// <summary>The first Label found in this slot, not the axis formatter's text: the card's title uses the Label too.</summary>
    private string SlotCaption(int i, int seriesCount)
    {
        for (int si = 0; si < seriesCount && si < _effectiveSeries.Count; si++)
            if (PointAt(si, i)?.Label is { } label) return label;
        return "";
    }

    #endregion

    #region Data table: the types

    /// <summary>The line types count slots to the end of the longest series, the others to the end of the first.</summary>
    private DataTableModel ValuesTable(ChartWords w, int seriesCount, bool lineLayout)
    {
        var series = _effectiveSeries;
        int sc = Math.Min(seriesCount, series.Count);
        int n = lineLayout ? series.Take(sc).Max(s => s.DataPoints.Count) : series[0].DataPoints.Count;
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        AddDataTableColumns(table, series.Take(sc).Select(s => (SeriesHead(s, w), new[] { SeriesHead(s, w) })).ToList());
        for (int i = 0; i < n; i++)
        {
            var cells = new string[sc];
            for (int si = 0; si < sc; si++) cells[si] = ValueCell(PointAt(si, i));
            table.Rows.Add(new(SlotCaption(i, sc), cells));
        }
        return table;
    }

    private DataTableModel StackedAreaTable(ChartWords w)
    {
        var series = _effectiveSeries;
        int sc = series.Count, n = series.Max(s => s.DataPoints.Count);
        var edges = StackEdges(n);
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        var groups = series.Select(s => (SeriesHead(s, w), new[] { SeriesHead(s, w) })).ToList();
        groups.Add((w.Total, new[] { w.Total }));
        AddDataTableColumns(table, groups);
        for (int i = 0; i < n; i++)
        {
            var cells = new string[sc + 1];
            for (int si = 0; si < sc; si++) cells[si] = edges[si][i] is null ? "" : ValueCell(PointAt(si, i));
            cells[sc] = StackTotal(i) is { } total ? Fmt(total) : "";
            table.Rows.Add(new(SlotCaption(i, sc), cells));
        }
        return table;
    }

    private DataTableModel Stack100Table(ChartWords w)
    {
        var series = _effectiveSeries;
        int sc = series.Count, n = series[0].DataPoints.Count;
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        AddDataTableColumns(table, series.Select(s => (SeriesHead(s, w), new[] { w.Value, w.Share })).ToList());
        for (int i = 0; i < n; i++)
        {
            var cells = new string[sc * 2];
            for (int si = 0; si < sc; si++)
            {
                cells[si * 2] = ValueCell(PointAt(si, i));
                cells[si * 2 + 1] = Stack100Share(si, i) is { } share ? Stack100ShareText(share, si, i) : "";
            }
            table.Rows.Add(new(SlotCaption(i, sc), cells));
        }
        return table;
    }

    private DataTableModel ParetoTable(ChartWords w, CultureInfo culture)
    {
        var series = _effectiveSeries;
        int sc = series.Count;
        var order = ParetoOrder();
        var cumulative = ParetoCumulative(order);
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        var groups = series.Select(s => (SeriesHead(s, w), new[] { SeriesHead(s, w) })).ToList();
        groups.Add((w.Cumulative, new[] { w.Cumulative }));
        AddDataTableColumns(table, groups);
        foreach (var i in order)
        {
            var cells = new string[sc + 1];
            for (int si = 0; si < sc; si++) cells[si] = ValueCell(PointAt(si, i));
            cells[sc] = cumulative[i] is { } pct ? ParetoCumulativeText(i, pct, culture) : "";
            table.Rows.Add(new(series[0].DataPoints[i]?.Label ?? "", cells));
        }
        return table;
    }

    private DataTableModel RangeTable(ChartWords w)
    {
        var series = _effectiveSeries;
        int sc = series.Count;
        bool area = Type == ChartType.RangeArea;
        int n = area ? series.Max(s => s.DataPoints.Count) : series[0].DataPoints.Count;
        var bands = Enumerable.Range(0, sc).Select(si => !area || BandSeries(si)).ToArray();
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        AddDataTableColumns(table, Enumerable.Range(0, sc).Select(si => (SeriesHead(series[si], w),
            bands[si] ? new[] { w.Low, w.High } : new[] { bands.Any(band => band) ? w.Value : SeriesHead(series[si], w) })).ToList());
        for (int i = 0; i < n; i++)
        {
            var cells = new List<string>();
            for (int si = 0; si < sc; si++)
            {
                var p = PointAt(si, i);
                bool drawn = ValueDrawn(p) && double.IsFinite(p!.Value2 ?? p.Value);
                if (!bands[si]) { cells.Add(drawn ? Fmt(p!.Value) : ""); continue; }
                if (!drawn) { cells.Add(""); cells.Add(""); continue; }
                var (lo, hi) = RangeEnds(p!);
                cells.Add(Fmt(lo));
                cells.Add(Fmt(hi));
            }
            table.Rows.Add(new(SlotCaption(i, area ? sc : 1), cells.ToArray()));
        }
        return table;
    }

    /// <summary>Target and Band columns only where some point has one.</summary>
    private DataTableModel BulletTable(ChartWords w)
    {
        var series = _effectiveSeries;
        int sc = series.Count, n = series[0].DataPoints.Count;
        bool anyTarget = false, anyBand = false;
        for (int si = 0; si < sc; si++)
            for (int i = 0; i < n; i++)
            {
                if (PointAt(si, i) is not { } p || !ValueDrawn(p)) continue;
                anyTarget |= BulletTarget(p) is not null;
                anyBand |= !string.IsNullOrEmpty(GaugeBands.At(GaugeRanges, p.Value)?.Label);
            }
        var columns = new List<string> { w.Actual };
        if (anyTarget) columns.Add(w.Target);
        if (anyBand) columns.Add(w.Band);
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        AddDataTableColumns(table, series.Select(s => (SeriesHead(s, w), columns.ToArray())).ToList());
        for (int i = 0; i < n; i++)
        {
            var cells = new List<string>();
            for (int si = 0; si < sc; si++)
            {
                var p = PointAt(si, i);
                bool drawn = ValueDrawn(p);
                cells.Add(drawn ? Fmt(p!.Value) : "");
                if (anyTarget) cells.Add(drawn && BulletTarget(p!) is { } target ? Fmt(target) : "");
                if (anyBand) cells.Add(drawn ? GaugeBands.At(GaugeRanges, p!.Value)?.Label ?? "" : "");
            }
            table.Rows.Add(new(SlotCaption(i, 1), cells.ToArray()));
        }
        return table;
    }

    private DataTableModel RadarTable(ChartWords w)
    {
        var series = _effectiveSeries;
        int sc = series.Count;
        var (labels, pointAt) = LabelGrid();
        int n = labels.Count;
        var table = new DataTableModel { RowHead = w.Category };
        AddDataTableColumns(table, series.Select(s => (SeriesHead(s, w), new[] { SeriesHead(s, w) })).ToList());
        for (int k = 0; k < n; k++)
        {
            var cells = new string[sc];
            for (int si = 0; si < sc; si++) cells[si] = pointAt[si * n + k] is var at && at >= 0 ? ValueCell(series[si].DataPoints[at]) : "";
            table.Rows.Add(new(labels[k], cells));
        }
        return table;
    }

    private DataTableModel HeatmapTable(ChartWords w)
    {
        var series = _effectiveSeries;
        var (labels, pointAt) = LabelGrid();
        int n = labels.Count;
        var table = new DataTableModel { RowHead = CategoryHead(YAxis, w) };
        for (int c = 0; c < n; c++) table.Columns.Add(new(c, null, labels[c]));
        for (int r = 0; r < series.Count; r++)
        {
            var cells = new string[n];
            for (int c = 0; c < n; c++)
            {
                int at = pointAt[r * n + c];
                cells[c] = at >= 0 && ValueDrawn(series[r].DataPoints[at]) ? Fmt(series[r].DataPoints[at].Value) : w.NoData;
            }
            table.Rows.Add(new(series[r].Name ?? "", cells));
        }
        return table;
    }

    private DataTableModel ScatterTable(ChartWords w)
    {
        var series = _effectiveSeries;
        bool bubble = Type == ChartType.Bubble;
        var names = ScatterNames(w);
        var marks = new List<(int Si, int I, double X, double Y, double? Size)>();
        for (int si = 0; si < series.Count; si++)
            for (int i = 0; i < series[si].DataPoints.Count; i++)
                if (ScatterPoint(series[si].DataPoints[i], bubble) is { } m) marks.Add((si, i, m.X, m.Y, m.Size));
        bool sizes = bubble && marks.Any(m => m.Size is not null);
        var table = new DataTableModel { RowHead = w.Category };
        AddDataTableColumns(table, new[] { ("", sizes ? new[] { names.X, names.Y, names.Size } : new[] { names.X, names.Y }) });
        foreach (var m in marks)
        {
            var rows = ScatterCardRows(m.X, m.Y, m.Size, names);
            var cells = rows.Select(row => row.Value).ToList();
            if (sizes && rows.Length < 3) cells.Add("");
            table.Rows.Add(new(ScatterTitle(m.Si, m.I), cells.ToArray()));
        }
        return table;
    }

    /// <summary>Lists every point, also those the drawing gathers into "Other".</summary>
    private DataTableModel PieTable(ChartWords w)
    {
        var pts = _effectiveSeries[0].DataPoints;
        var shares = PieShares(pts);
        bool shown = EffectiveShareBase != ChartShareBase.None;
        var table = new DataTableModel { RowHead = w.Category };
        AddDataTableColumns(table, new[] { ("", shown ? new[] { w.Value, w.Share } : new[] { w.Value }) });
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            string value = ValueCell(p), share = "";
            if (shown && p is not null && shares.TryGetValue(i, out var pct))
            {
                var rows = MakeCtx(0, i, "", p.Label ?? "", p.Value, pct).Fields;
                value = rows[0].Value;
                share = rows.Count > 1 ? rows[1].Value : "";
            }
            table.Rows.Add(new(p?.Label ?? "", shown ? new[] { value, share } : new[] { value }));
        }
        return table;
    }

    private DataTableModel TreemapTable(ChartWords w, CultureInfo shareCulture)
    {
        var shares = TreemapShares();
        bool shown = EffectiveShareBase != ChartShareBase.None;
        var table = new DataTableModel { RowHead = w.Category };
        AddDataTableColumns(table, new[] { ("", shown ? new[] { w.Value, w.Share } : new[] { w.Value }) });
        for (int si = 0; si < _effectiveSeries.Count; si++)
        {
            var pts = _effectiveSeries[si].DataPoints;
            for (int pi = 0; pi < pts.Count; pi++)
            {
                var p = pts[pi];
                string head = p is null ? "" : !string.IsNullOrWhiteSpace(p.Category) ? $"{p.Category}: {p.Label}" : p.Label ?? "";
                string value = ValueCell(p), share = "";
                if (shares.TryGetValue((si, pi), out var pct))
                {
                    var rows = TreemapCardRows(si, pi, pct, shown, w, shareCulture);
                    value = rows[0].Value;
                    share = rows.Length > 1 ? rows[1].Value : "";
                }
                table.Rows.Add(new(head, shown ? new[] { value, share } : new[] { value }));
            }
        }
        return table;
    }

    private DataTableModel FunnelTable(ChartWords w)
    {
        var pts = _effectiveSeries[0].DataPoints;
        var (stages, shareText, basis, _) = FunnelShares();
        string? shareHead = basis switch
        {
            ChartShareBase.None => null,
            ChartShareBase.First => w.OfFirstStage,
            ChartShareBase.Previous => Type == ChartType.Pyramid ? w.OfLevelBelow : w.OfPreviousStage,
            _ => w.Share,
        };
        var stageOf = new Dictionary<int, int>();
        for (int s = 0; s < stages.Count; s++) stageOf[stages[s].I] = s;
        var table = new DataTableModel { RowHead = w.Category };
        AddDataTableColumns(table, new[] { ("", shareHead is null ? new[] { w.Value } : new[] { w.Value, shareHead }) });
        for (int i = 0; i < pts.Count; i++)
        {
            string value = ValueCell(pts[i]);
            string share = stageOf.TryGetValue(i, out var s) ? shareText[s] ?? "" : "";
            table.Rows.Add(new(pts[i]?.Label ?? "", shareHead is null ? new[] { value } : new[] { value, share }));
        }
        return table;
    }

    /// <summary>A total has no Change.</summary>
    private DataTableModel WaterfallTable(ChartWords w)
    {
        var pts = _effectiveSeries[0].DataPoints;
        var steps = WaterfallSteps(pts).ToDictionary(step => step.I);
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        AddDataTableColumns(table, new[] { ("", new[] { w.Change, w.RunningTotal }) });
        for (int i = 0; i < pts.Count; i++)
        {
            string[] cells = { "", "" };
            if (steps.TryGetValue(i, out var step))
            {
                var rows = WaterfallCardRows(step, w);
                cells = step.Role == WaterfallRole.Total ? new[] { "", rows[0].Value } : new[] { rows[0].Value, rows[1].Value };
            }
            table.Rows.Add(new(pts[i]?.Label ?? "", cells));
        }
        return table;
    }

    private DataTableModel HistogramTable(ChartWords w, CultureInfo culture)
    {
        var pts = _effectiveSeries[0].DataPoints;
        bool edges = HistogramEdges(pts);
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        AddDataTableColumns(table, new[] { (w.Count, new[] { w.Count }) });
        for (int i = 0; i < pts.Count; i++) table.Rows.Add(new(HistogramBinName(pts, i, edges, culture), new[] { ValueCell(pts[i]) }));
        return table;
    }

    private DataTableModel BoxTable(ChartWords w, CultureInfo culture)
    {
        var series = _effectiveSeries;
        int sc = series.Count, n = series.Max(s => s.DataPoints.Count);
        var boxes = new BoxValues?[sc, n];
        bool anyMean = false, anyOutliers = false;
        for (int si = 0; si < sc; si++)
            for (int i = 0; i < n; i++)
                if (BoxNumbers(PointAt(si, i)) is { } b)
                {
                    boxes[si, i] = b;
                    anyMean |= b.Mean is not null;
                    anyOutliers |= b.Outliers.Length > 0;
                }
        var columns = new List<string> { w.High, w.Q3, w.Median, w.Q1, w.Low };
        if (anyMean) columns.Add(w.Mean);
        if (anyOutliers) columns.Add(w.Outliers);
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        AddDataTableColumns(table, series.Select(s => (SeriesHead(s, w), columns.ToArray())).ToList());
        for (int i = 0; i < n; i++)
        {
            var cells = new List<string>();
            for (int si = 0; si < sc; si++)
            {
                if (boxes[si, i] is not { } b) { cells.AddRange(Enumerable.Repeat("", columns.Count)); continue; }
                var rows = BoxCardRows(b, w, culture);
                cells.AddRange(rows.Take(5).Select(row => row.Value));
                if (anyMean) cells.Add(b.Mean is null ? "" : rows[5].Value);
                if (anyOutliers) cells.Add(b.Outliers.Length > 0 ? rows[^1].Value : 0.ToString("N0", culture));
            }
            table.Rows.Add(new(SlotCaption(i, sc), cells.ToArray()));
        }
        return table;
    }

    private DataTableModel FinancialTable(ChartWords w)
    {
        var pts = _effectiveSeries[0].DataPoints;
        bool ohlc = Type != ChartType.HighLow;
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        AddDataTableColumns(table, new[] { ("", ohlc ? new[] { w.Open, w.High, w.Low, w.Close } : new[] { w.High, w.Low }) });
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            var cells = FinancialDrawn(p, ohlc) ? FinancialCardRows(p!, w).Select(row => row.Value).ToArray() : Enumerable.Repeat("", ohlc ? 4 : 2).ToArray();
            table.Rows.Add(new(p?.Label ?? "", cells));
        }
        return table;
    }

    private DataTableModel GanttTable(ChartWords w, CultureInfo culture)
    {
        var pts = _effectiveSeries[0].DataPoints;
        var table = new DataTableModel { RowHead = CategoryHead(XAxis, w) };
        AddDataTableColumns(table, new[] { ("", new[] { w.Start, w.End }) });
        foreach (var p in pts)
        {
            if (p is null) { table.Rows.Add(new("", new[] { "", "" })); continue; }
            var rows = GanttCardRows(p.Value, p.Value2 ?? p.Value + 1, w, culture);
            table.Rows.Add(new(p.Label ?? "", new[] { rows[0].Value, rows[1].Value }));
        }
        return table;
    }

    private DataTableModel SankeyTable(ChartWords w)
    {
        var table = new DataTableModel { RowHead = w.From };
        AddDataTableColumns(table, new[] { ("", new[] { w.To, w.Flow }) });
        foreach (var s in _effectiveSeries)
            foreach (var p in s.DataPoints)
            {
                if (p is null) continue;
                table.Rows.Add(new(FlowNodeLabel(p.Label?.Trim() ?? ""), new[] { FlowNodeLabel(p.Category?.Trim() ?? ""), ValueCell(p) }));
            }
        return table;
    }

    /// <summary>A pointer without a Label is left out, as no word names it.</summary>
    private DataTableModel GaugeTable(ChartWords w, CultureInfo culture)
    {
        double value = GaugeReading();
        string valueFormat = LabelFormat, tickFormat = FormatOk(GaugeLabelFormat) ? GaugeLabelFormat : "0";
        var columns = new List<string> { w.Value };
        var cells = new List<string> { (value + 0.0).ToString(valueFormat, culture) };
        foreach (var pointer in GaugePointers ?? Array.Empty<GaugePointer>())
        {
            if (pointer is null || string.IsNullOrWhiteSpace(pointer.Label)) continue;
            columns.Add(pointer.Label);
            cells.Add((pointer.Value + 0.0).ToString(valueFormat, culture));
        }
        columns.Add(w.Min);
        cells.Add(((GaugeMin ?? 0) + 0.0).ToString(tickFormat, culture));
        columns.Add(w.Max);
        cells.Add(((GaugeMax ?? 100) + 0.0).ToString(tickFormat, culture));
        if (GaugeBands.At(GaugeRanges, value)?.Label is { Length: > 0 } band)
        {
            columns.Add(w.Band);
            cells.Add(band);
        }
        var table = new DataTableModel();
        AddDataTableColumns(table, new[] { ("", columns.ToArray()) });
        table.Rows.Add(new("", cells.ToArray()));
        return table;
    }

    private DataTableModel KpiTable(ChartWords w)
    {
        var columns = new List<string> { string.IsNullOrWhiteSpace(KpiLabel) ? w.Value : KpiLabel };
        var cells = new List<string> { KpiValue ?? "" };
        if (!string.IsNullOrEmpty(KpiTrend))
        {
            columns.Add(w.Change);
            cells.Add(KpiTrend);
        }
        var table = new DataTableModel();
        AddDataTableColumns(table, new[] { ("", columns.ToArray()) });
        table.Rows.Add(new("", cells.ToArray()));
        return table;
    }

    private DataTableModel? LegacyTable(ChartWords w)
    {
        var table = new DataTableModel { RowHead = w.Category };
        if (Bars is { Count: > 0 })
        {
            AddDataTableColumns(table, new[] { (w.Value, new[] { w.Value }) });
            foreach (var bar in Bars)
                if (bar is not null) table.Rows.Add(new(bar.Label ?? "", new[] { double.IsFinite(bar.Value) ? Fmt(bar.Value) : "" }));
            return table;
        }
        if (_resolvedRows.Count == 0 || ValueFields is not { Count: > 0 } fields) return null;
        AddDataTableColumns(table, Enumerable.Range(0, fields.Count)
            .Select(k => k < (ValueLabels?.Count ?? 0) ? ValueLabels![k] : fields[k]).Select(name => (name, new[] { name })).ToList());
        foreach (var row in _resolvedRows)
            table.Rows.Add(new(row.Label ?? "", row.Values.Select(v => double.IsFinite(v) ? Fmt(v) : "").ToArray()));
        return table;
    }

    #endregion

    #region Data table: builders shared with the card
    // Each builder here repeats what a screen drawing works out for its own card, except the stack builders, which both call. Change both
    // sides together.

    /// <summary>Signed percent of the stack's absolute sum. Null where the point draws nothing.</summary>
    private double? Stack100Share(int si, int i)
    {
        if (PointAt(si, i) is not { } p || !ValueDrawn(p)) return null;
        var lines = Type == ChartType.ComboBarLine ? ComboLineSeries() : new HashSet<int>();
        double pos = 0, neg = 0;
        for (int s = 0; s < _effectiveSeries.Count; s++)
        {
            if (lines.Contains(s) || PointAt(s, i) is not { } q || !ValueDrawn(q)) continue;
            if (q.Value >= 0) pos += q.Value; else neg += q.Value;
        }
        double total = pos - neg, v = total > 0 ? p.Value / total * 100 : 0;
        return double.IsFinite(v) ? v : null;
    }

    /// <summary>Twin of StackShare in RenderBarScreen.</summary>
    private string Stack100ShareText(double share, int si, int i) =>
        ShareText(Math.Abs(share), TooltipText(share), i, _effectiveSeries[si].DataPoints.Count, PointAt(si, i), _effectiveSeries[si]);

    // Shared by the drawing, the card and the table of StackedArea.

    /// <summary>Lo is the running total of the same sign before this series, Hi adds its value. Null for a gap: the series after it sit
    /// lower.</summary>
    private (double Lo, double Hi)?[] StackSlot(int i, IReadOnlySet<int>? skip = null)
    {
        var slot = new (double Lo, double Hi)?[_effectiveSeries.Count];
        double pos = 0, neg = 0;
        for (int si = 0; si < slot.Length; si++)
        {
            if (skip?.Contains(si) == true || PointAt(si, i) is not { } p || !ValueDrawn(p)) continue;
            double lo = p.Value >= 0 ? pos : neg, hi = lo + p.Value;
            if (!double.IsFinite(hi)) continue;
            slot[si] = (lo, hi);
            if (p.Value >= 0) pos = hi; else neg = hi;
        }
        return slot;
    }

    /// <summary>Indexed by series, then by slot.</summary>
    private (double Lo, double Hi)?[][] StackEdges(int n, IReadOnlySet<int>? skip = null)
    {
        var edges = new (double Lo, double Hi)?[_effectiveSeries.Count][];
        for (int si = 0; si < edges.Length; si++) edges[si] = new (double Lo, double Hi)?[n];
        for (int i = 0; i < n; i++)
        {
            var slot = StackSlot(i, skip);
            for (int si = 0; si < slot.Length; si++) edges[si][i] = slot[si];
        }
        return edges;
    }

    /// <summary>Null where no series draws in the slot or the sum is not finite.</summary>
    private double? StackTotal(int i, IReadOnlySet<int>? skip = null)
    {
        var slot = StackSlot(i, skip);
        double sum = 0;
        bool any = false;
        for (int si = 0; si < slot.Length; si++)
        {
            if (slot[si] is null) continue;
            sum += _effectiveSeries[si].DataPoints[i].Value;
            any = true;
        }
        return any && double.IsFinite(sum) ? sum : null;
    }

    /// <summary>Every point of a slot gets the same rows.</summary>
    private ChartTooltipField[] StackCardRows(int i, ChartWords w, IReadOnlySet<int>? skip = null)
    {
        var slot = StackSlot(i, skip);
        var rows = new List<ChartTooltipField>(slot.Length + 1);
        for (int si = 0; si < slot.Length; si++)
            if (slot[si] is not null) rows.Add(new(SeriesHead(_effectiveSeries[si], w), Fmt(_effectiveSeries[si].DataPoints[i].Value)));
        if (StackTotal(i, skip) is { } total) rows.Add(new(w.Total, Fmt(total)));
        return rows.ToArray();
    }

    private int[] ParetoOrder()
    {
        var first = _effectiveSeries[0].DataPoints;
        return Enumerable.Range(0, first.Count).OrderByDescending(i => ValueDrawn(first[i]) ? first[i].Value : double.NegativeInfinity).ToArray();
    }

    /// <summary>Null for a point that is not on the line: not drawn, zero or negative.</summary>
    private double?[] ParetoCumulative(int[] order)
    {
        var first = _effectiveSeries[0].DataPoints;
        var result = new double?[first.Count];
        double total = first.Where(p => ValueDrawn(p) && p.Value > 0).Sum(p => p.Value), cum = 0;
        foreach (var i in order)
        {
            if (!ValueDrawn(first[i]) || first[i].Value <= 0) continue;
            cum += first[i].Value;
            result[i] = double.IsFinite(total) && total > 0 ? Math.Min(100, cum / total * 100) : 0;
        }
        return result;
    }

    private string ParetoCumulativeText(int i, double pct, CultureInfo culture)
    {
        var first = _effectiveSeries[0].DataPoints;
        return ShareText(pct, pct.ToString("0.#", culture) + "%", i, first.Count, first[i], _effectiveSeries[0]);
    }

    /// <summary>Place of each point as [series * count + label], -1 for none. The second point of a series with the same Label takes a
    /// second place, so M T W T F S S keeps seven.</summary>
    private (List<string> Labels, int[] PointAt) LabelGrid()
    {
        var series = _effectiveSeries;
        var labels = new List<string>();
        var placeOf = new Dictionary<(string Label, int Turn), int>();
        var points = new List<(int Series, int Place, int Index)>();
        for (int si = 0; si < series.Count; si++)
        {
            var turns = new Dictionary<string, int>(StringComparer.Ordinal);
            var pts = series[si].DataPoints;
            for (int i = 0; i < pts.Count; i++)
            {
                if (pts[i] is not { } p) continue;
                string label = p.Label ?? "";
                int turn = turns[label] = turns.GetValueOrDefault(label) + 1;
                if (placeOf.TryAdd((label, turn), labels.Count)) labels.Add(label);
                points.Add((si, placeOf[(label, turn)], i));
            }
        }
        var pointAt = new int[series.Count * labels.Count];
        Array.Fill(pointAt, -1);
        foreach (var (si, place, i) in points) pointAt[si * labels.Count + place] = i;
        return (labels, pointAt);
    }

    private ChartTooltipField[] WaterfallCardRows(WaterfallStep step, ChartWords w) => step.Role == WaterfallRole.Total
        ? new[] { new ChartTooltipField(w.Total, Fmt(step.To)) }
        : new[] { new ChartTooltipField(w.Change, (step.Delta > 0 ? "+" : "") + Fmt(step.Delta)), new ChartTooltipField(w.RunningTotal, Fmt(step.To)) };

    /// <summary>All drawn bins need edges, else none is drawn by its edges.</summary>
    private static bool HistogramEdges(IReadOnlyList<ChartDataPoint> pts)
    {
        static bool HasEdges(ChartDataPoint p) => p.BinStart is { } a && p.BinEnd is { } b && double.IsFinite(a) && double.IsFinite(b) && b > a;
        var drawn = pts.Where(ValueDrawn).ToList();
        if (drawn.Count == 0 || !drawn.All(HasEdges)) return false;
        double lo = drawn.Min(p => p.BinStart!.Value), hi = drawn.Max(p => p.BinEnd!.Value);
        return double.IsFinite(hi - lo) && hi > lo;
    }

    private string HistogramBinName(IReadOnlyList<ChartDataPoint> pts, int i, bool edges, CultureInfo culture)
    {
        var p = pts[i];
        if (p?.Label is { Length: > 0 } label) return label;
        if (!edges || p?.BinStart is not { } start || p.BinEnd is not { } end) return "";
        string Edge(double edge) => (edge + 0.0).ToString(AxisFormat(XAxis) ?? "#,0.###############", culture);
        return Edge(start) + "–" + Edge(end);
    }

    private readonly record struct BoxValues(double Low, double Q1, double Median, double Q3, double High, double[] Outliers, double? Mean);

    /// <summary>Missing quartiles fall back to the whisker ends, a missing median to halfway between the quartiles. Null where no box is
    /// drawn.</summary>
    private static BoxValues? BoxNumbers(ChartDataPoint? p)
    {
        if (p is null || p.IsEmpty) return null;
        double w1 = p.Value, w2 = p.Value2 ?? p.Value;
        double low = Math.Min(w1, w2), high = Math.Max(w1, w2);
        double qa = p.Value3 ?? low, qb = p.Value4 ?? high;
        double q1 = Math.Min(qa, qb), q3 = Math.Max(qa, qb);
        double median = p.Value5 ?? q1 / 2 + q3 / 2;
        if (!(double.IsFinite(low) && double.IsFinite(high) && double.IsFinite(q1) && double.IsFinite(q3) && double.IsFinite(median))) return null;
        var outliers = p.Outliers?.Where(double.IsFinite).ToArray() ?? Array.Empty<double>();
        double? mean = p.Mean is { } m && double.IsFinite(m) ? m : null;
        return new(low, q1, median, q3, high, outliers, mean);
    }

    private ChartTooltipField[] BoxCardRows(BoxValues b, ChartWords w, CultureInfo culture)
    {
        var rows = new List<ChartTooltipField>
        {
            new(w.High, Fmt(b.High)), new(w.Q3, Fmt(b.Q3)), new(w.Median, Fmt(b.Median)), new(w.Q1, Fmt(b.Q1)), new(w.Low, Fmt(b.Low)),
        };
        if (b.Mean is { } mean) rows.Add(new(w.Mean, Fmt(mean)));
        if (b.Outliers.Length > 0) rows.Add(new(w.Outliers, b.Outliers.Length.ToString("N0", culture)));
        return rows.ToArray();
    }

    /// <summary>Null for a point that is skipped. The Label is read as an invariant number.</summary>
    private static (double X, double Y, double? Size)? ScatterPoint(ChartDataPoint? p, bool bubble)
    {
        if (p is null || p.IsEmpty || !double.IsFinite(p.Value)) return null;
        if (!TryReadX(p.Label, out var x)) return null;
        double? size = null;
        if (bubble && p.Value2 is { } v2)
        {
            if (!double.IsFinite(v2)) return null;
            size = v2;
        }
        return (x, p.Value, size);
    }

    private (string X, string Y, string Size) ScatterNames(ChartWords w) => (
        string.IsNullOrEmpty(XAxis?.Title) ? w.X : XAxis!.Title!,
        string.IsNullOrEmpty(YAxis?.Title) ? w.Y : YAxis!.Title!,
        string.IsNullOrEmpty(SizeLabel) ? w.Volume : SizeLabel!);

    private string ScatterTitle(int si, int i)
    {
        var p = _effectiveSeries[si].DataPoints[i];
        return !string.IsNullOrWhiteSpace(p.Category) ? p.Category! : string.IsNullOrEmpty(_effectiveSeries[si].Name) ? p.Label ?? "" : _effectiveSeries[si].Name;
    }

    private ChartTooltipField[] ScatterCardRows(double x, double y, double? size, (string X, string Y, string Size) names) =>
        Type == ChartType.Bubble && size is { } s
            ? new[] { new ChartTooltipField(names.X, Fmt(x)), new ChartTooltipField(names.Y, Fmt(y)), new ChartTooltipField(names.Size, Fmt(s)) }
            : new[] { new ChartTooltipField(names.X, Fmt(x)), new ChartTooltipField(names.Y, Fmt(y)) };

    /// <summary>Shares by point index. When the total overflows, the values are divided by the largest first.</summary>
    private static Dictionary<int, double> PieShares(IReadOnlyList<ChartDataPoint> pts)
    {
        var kept = new List<(int I, double V)>();
        for (int i = 0; i < pts.Count; i++)
            if (pts[i] is { IsEmpty: false } p && double.IsFinite(p.Value) && p.Value > 0) kept.Add((i, p.Value));
        var shares = new Dictionary<int, double>();
        if (kept.Count == 0) return shares;
        double largest = kept.Max(k => k.V), units = kept.Sum(k => k.V / largest), total = kept.Sum(k => k.V);
        foreach (var (i, v) in kept) shares[i] = double.IsFinite(total) ? SharePercent(v, total) : v / largest / units * 100;
        return shares;
    }

    /// <summary>Sized by the absolute value.</summary>
    private Dictionary<(int Si, int Pi), double> TreemapShares()
    {
        var leaves = new List<(int Si, int Pi, double V)>();
        for (int si = 0; si < _effectiveSeries.Count; si++)
        {
            var pts = _effectiveSeries[si].DataPoints;
            for (int pi = 0; pi < pts.Count; pi++)
                if (TreemapDrawn(pts[pi])) leaves.Add((si, pi, Math.Abs(pts[pi].Value)));
        }
        var shares = new Dictionary<(int Si, int Pi), double>();
        if (leaves.Count == 0) return shares;
        double largest = leaves.Max(l => l.V), units = leaves.Sum(l => l.V / largest), total = leaves.Sum(l => l.V);
        foreach (var (si, pi, v) in leaves) shares[(si, pi)] = double.IsFinite(total) && total > 0 ? v / total * 100 : v / largest / units * 100;
        return shares;
    }

    private ChartTooltipField[] TreemapCardRows(int si, int pi, double share, bool shown, ChartWords w, CultureInfo shareCulture)
    {
        var series = _effectiveSeries[si];
        var point = series.DataPoints[pi];
        var value = new ChartTooltipField(w.Value, Fmt(point.Value));
        if (!shown) return new[] { value };
        var text = ShareText(share, share.ToString("F1", shareCulture) + "%", pi, series.DataPoints.Count, point, series);
        return CardRows(value, text.Length > 0 ? new ChartTooltipField(w.Share, text) : null);
    }

    /// <summary>ShareText is null with ShareBase None or a base of 0. Max at or below zero means an empty drawing.</summary>
    private (List<(int I, ChartDataPoint P)> Stages, string?[] ShareText, ChartShareBase Basis, double Max) FunnelShares()
    {
        var pts = _effectiveSeries[0].DataPoints;
        var stages = new List<(int I, ChartDataPoint P)>();
        for (int i = 0; i < pts.Count; i++)
            if (pts[i] is { IsEmpty: false } point && double.IsFinite(point.Value) && point.Value >= 0) stages.Add((i, point));
        double max = stages.Count > 0 ? stages.Max(s => s.P.Value) : 0;
        var basis = EffectiveShareBase;
        int n = stages.Count;
        if (!(max > 0)) return (stages, new string?[n], basis, max);
        double total = stages.Sum(s => s.P.Value), units = stages.Sum(s => s.P.Value / max);
        var counts = stages.Select(s => s.P.Value).ToArray();
        double? ShareOf(int s) => basis switch
        {
            ChartShareBase.None => null,
            ChartShareBase.Total => double.IsFinite(total) ? SharePercent(counts[s], total) : counts[s] / max / units * 100,
            ChartShareBase.First => FunnelRates.OfFirst(counts, s),
            _ => FunnelRates.OfPrevious(counts, s),
        };
        var shareOf = Enumerable.Range(0, n).Select(ShareOf).ToArray();
        var written = PartPercents(shareOf);
        var text = Enumerable.Range(0, n)
            .Select(s => shareOf[s] is { } pct ? ShareText(pct, written[s]!, stages[s].I, pts.Count, stages[s].P, _effectiveSeries[0]) : null).ToArray();
        return (stages, text, basis, max);
    }

    private static bool FinancialDrawn(ChartDataPoint? p, bool ohlc) =>
        p is { IsEmpty: false } && double.IsFinite(p.Low) && double.IsFinite(p.High) && (!ohlc || double.IsFinite(p.Open) && double.IsFinite(p.Close));

    private ChartTooltipField[] FinancialCardRows(ChartDataPoint p, ChartWords w)
    {
        var cardFormat = TooltipValueFormat ?? ValueFormat;
        ChartTooltipField Price(string name, double value) => new(name, TooltipNumber(value, Fmt(value, cardFormat)));
        return Type == ChartType.HighLow
            ? new[] { Price(w.High, p.High), Price(w.Low, p.Low) }
            : new[] { Price(w.Open, p.Open), Price(w.High, p.High), Price(w.Low, p.Low), Price(w.Close, p.Close) };
    }

    private static ChartTooltipField[] GanttCardRows(double start, double end, ChartWords w, CultureInfo culture) =>
        new[] { new ChartTooltipField(w.Start, start.ToString("F0", culture)), new ChartTooltipField(w.End, end.ToString("F0", culture)) };

    /// <summary>The Label of the first node with this trimmed Name, else the name.</summary>
    private string FlowNodeLabel(string name)
    {
        if (name.Length == 0 || Flow?.Nodes is not { } nodes) return name;
        foreach (var node in nodes)
            if (node?.Name is not null && node.Name.Trim() == name) return node.Label is { Length: > 0 } label ? label : name;
        return name;
    }

    private double GaugeReading() => GaugeValue ?? _effectiveSeries.FirstOrDefault()?.DataPoints.FirstOrDefault()?.Value ?? 0;

    #endregion

    #region Data table: the markup

    /// <summary>The hidden style sits on a div, not on the table: a table takes width and height as minimums and would keep its full
    /// size.</summary>
    private void WriteDataTable(RenderTreeBuilder builder, DataTableModel table, bool details, bool inline, string summary)
    {
        if (details)
        {
            builder.OpenElement(0, "details");
            builder.AddAttribute(1, "class", "fx-chart-details");
            builder.OpenElement(2, "summary");
            builder.AddContent(3, summary);
            builder.CloseElement();
        }
        else
        {
            // See DataTableHiddenHolderStyle. Closed after the table.
            if (inline)
            {
                builder.OpenElement(35, "div");
                builder.AddAttribute(36, "style", DataTableHiddenHolderStyle);
            }
            builder.OpenElement(4, "div");
            builder.AddAttribute(5, "class", "fx-chart-table-vh");
            if (inline) builder.AddAttribute(6, "style", DataTableHiddenStyle);
        }
        builder.OpenElement(7, "table");
        builder.AddAttribute(8, "class", "fx-chart-table");
        if (!string.IsNullOrEmpty(Title))
        {
            builder.OpenElement(9, "caption");
            builder.AddContent(10, Title);
            builder.CloseElement();
        }

        bool nested = table.Columns.Any(c => c.GroupName is not null);
        var runs = new List<(int Count, string Name)>();
        for (int c = 0; c < table.Columns.Count; c++)
        {
            if (c > 0 && table.Columns[c - 1].Group == table.Columns[c].Group) runs[^1] = (runs[^1].Count + 1, runs[^1].Name);
            else runs.Add((1, table.Columns[c].GroupName ?? ""));
        }
        if (nested)
        {
            if (table.RowHead is not null)
            {
                builder.OpenElement(11, "colgroup");
                builder.CloseElement();
            }
            foreach (var run in runs)
            {
                builder.OpenElement(12, "colgroup");
                if (run.Count > 1) builder.AddAttribute(13, "span", run.Count.ToString(CultureInfo.InvariantCulture));
                builder.CloseElement();
            }
        }

        builder.OpenElement(14, "thead");
        builder.OpenElement(15, "tr");
        if (table.RowHead is not null)
        {
            builder.OpenElement(16, "th");
            builder.AddAttribute(17, "scope", "col");
            if (nested) builder.AddAttribute(18, "rowspan", "2");
            builder.AddContent(19, table.RowHead);
            builder.CloseElement();
        }
        if (nested)
        {
            foreach (var run in runs)
            {
                builder.OpenElement(20, "th");
                builder.AddAttribute(21, "scope", "colgroup");
                if (run.Count > 1) builder.AddAttribute(22, "colspan", run.Count.ToString(CultureInfo.InvariantCulture));
                builder.AddContent(23, run.Name);
                builder.CloseElement();
            }
            builder.CloseElement();
            builder.OpenElement(24, "tr");
        }
        foreach (var column in table.Columns)
        {
            builder.OpenElement(25, "th");
            builder.AddAttribute(26, "scope", "col");
            builder.AddContent(27, column.Name);
            builder.CloseElement();
        }
        builder.CloseElement();
        builder.CloseElement();

        builder.OpenElement(28, "tbody");
        foreach (var row in table.Rows)
        {
            builder.OpenElement(29, "tr");
            if (table.RowHead is not null)
            {
                builder.OpenElement(30, "th");
                builder.AddAttribute(31, "scope", "row");
                builder.AddContent(32, row.Head);
                builder.CloseElement();
            }
            foreach (var cell in row.Cells)
            {
                builder.OpenElement(33, "td");
                builder.AddContent(34, cell);
                builder.CloseElement();
            }
            builder.CloseElement();
        }
        builder.CloseElement();
        builder.CloseElement();
        builder.CloseElement();
        if (!details && inline) builder.CloseElement();
    }

    #endregion
}
