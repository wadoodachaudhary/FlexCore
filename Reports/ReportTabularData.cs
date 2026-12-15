using System.Globalization;
using System.Text;
using Fx.ControlKit.Grid;

namespace Fx.ControlKit.Reports;

public sealed record ReportTabularColumn(string Caption, int WidthTwips, bool IsRowHeader = false, bool IsGrandTotal = false);
public sealed record ReportTabularRow(IReadOnlyList<string> Cells, bool IsTotal = false);
public sealed record ReportTableFragment(IReadOnlyList<ReportTabularColumn> Columns, IReadOnlyList<string> Cells,
    int Pane, int Row, int Line, bool IsHeader, bool IsTotal, int HeightTwips)
{
    public string RegionId { get; init; } = "";
    public ReportNativeCrossTabLayout? NativeCrossTab { get; init; }
    public IReadOnlyList<ReportTableCellFragment>? LayoutCells { get; init; }
    public IReadOnlyList<ReportTableFragment> ContinuationHeaders { get; init; } = [];
    public bool KeepWithNext { get; init; }
    public IReadOnlyList<IReadOnlyList<string>>? StackFills { get; init; }
    public IReadOnlyList<ReportNativeCrossTabCellStyle?>? CellStyles { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsGrandTotalRow { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsLastRow { get; init; }
}
public sealed record ReportTableCellFragment(int Column, int ColumnSpan, string Text, ReportTableFragment? Nested,
    bool First, bool Last, int SourceRow, int SourceColumn);
public sealed record ReportTablePane(IReadOnlyList<ReportTableFragment> Headers, IReadOnlyList<ReportTableFragment> Rows);

/// <summary>Evaluated table cells. Pagination never re-queries or recomputes partial-page totals.</summary>
public sealed partial record ReportTabularData(IReadOnlyList<ReportTabularColumn> Columns, IReadOnlyList<ReportTabularRow> Rows, int RepeatedColumns)
{
    public ReportNativeCrossTabLayout? NativeCrossTab { get; init; }
    private IReadOnlyList<IReadOnlyList<IReadOnlyList<string>>>? StackBackgrounds { get; init; }
    private IReadOnlyList<ReportNativeCrossTabCellStyle?>? ParentHeaderStyles { get; init; }
    private IReadOnlyList<string>? ParentHeadings { get; init; }
    // Nested column groups print one heading row per group in place of ParentHeadings.
    private IReadOnlyList<ParentHeadingRow>? ParentHeadingRows { get; init; }
    private IReadOnlyList<IReadOnlyList<ReportNativeCrossTabCellStyle?>>? NativeCellStyles { get; init; }
    private IReadOnlyList<ReportNativeCrossTabCellStyle?>? NativeHeaderStyles { get; init; }
    internal Action<IDictionary<string, object?>>? PrintCellFormulas { get; private init; }
    private IReadOnlyList<IReadOnlyList<ReportTableCellFragment>>? NativeRowLabelCells { get; init; }
    private IReadOnlyList<int>? NativeRowHeights { get; init; }
    private IReadOnlyList<bool>? NativeGrandTotalRows { get; init; }
    private readonly Dictionary<(int Width, decimal Font, int Height, bool KeepColumns), IReadOnlyList<ReportTablePane>> _panes = new();
    internal static ReportTabularData Create(ReportDesignerElement element, ReportAnalysisSnapshot snapshot)
    {
        var definition = snapshot.Definition;
        if (element.Kind == "Table")
        {
            if ((long)snapshot.Rows.Count * definition.TableColumns.Count > 2000000) throw new InvalidDataException("Table exceeds two million cells.");
            var result = new ReportTabularData(definition.TableColumns.Select(c => new ReportTabularColumn(c.Caption.Length == 0 ? FieldLabel(c.Field) : c.Caption, c.WidthTwips)).ToArray(),
                snapshot.Rows.Select(row => new ReportTabularRow(definition.TableColumns.Select(c =>
                    Format(row.GetValueOrDefault(c.Field), c.Format)).ToArray())).ToArray(), 0);
            return result.WithCells(element, snapshot, cell => snapshot.Rows.Skip(cell.Row).Take(cell.RowSpan).ToArray());
        }
        if (definition.NativeCrossTab is { ColumnSumFormat.Length: > 0 } grid)
        {
            var field = definition.ColumnFields.Single();
            var columnGrouping = new ReportAnalysisGrouping(definition, snapshot.Rows.Select(row => new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase)));
            var columnGroups = columnGrouping.Rows.GroupBy(record => columnGrouping.Value(record, field)).OrderBy(group => group.Key).ToList();
            if (definition.DescendingFields.Contains(field, StringComparer.OrdinalIgnoreCase)) columnGroups.Reverse();
            var headings = new List<ReportTabularColumn>();
            var values = new List<string[]>();
            if (grid.RowTotalLabelStyle?.Suppressed != true)
            {
                headings.Add(new("", definition.RowHeaderWidthTwips, true));
                values.Add([grid.Appearance!.RowTotalCaption]);
            }
            string Summary(IEnumerable<Dictionary<string, object>> records, ReportAnalysisMeasure measure, string format)
            {
                var present = records.Select(record => record.GetValueOrDefault(measure.Field))
                    .Where(value => value is not null and not DBNull).ToArray();
                if (measure.Aggregate == ReportAggregateType.Count) return FormatSummary(Share(measure, present.Length), format);
                if (measure.Aggregate == ReportAggregateType.Median)
                    return Format(Share(measure, ReportValueFormatting.ExtendedAggregate(present, measure.Aggregate)), format);
                var sum = present.Sum(value => Convert.ToDecimal(value, CultureInfo.InvariantCulture));
                if (measure.Aggregate == ReportAggregateType.Average && present.Length == 0) return "";
                return FormatSummary(Share(measure, measure.Aggregate == ReportAggregateType.Average ? sum / present.Length : sum), format);
            }
            // Only column totals print here, so a percentage of the column total is each total's share of itself.
            object Share(ReportAnalysisMeasure measure, object value) => measure.PercentOfColumnTotal is null ? value : Percent(value, value);
            // A cell holds one line per summary, each in its own format (sample "Field in Crosstab Text object" counts and sums its orders).
            var columnFormats = grid.ColumnSumFormat.Split(','); var totalFormats = grid.TotalSumFormat.Split(',');
            string[] Stack(IEnumerable<Dictionary<string, object>> records, string[] formats) => definition.Measures.Select((measure, index) =>
                Summary(records, measure, index < formats.Length ? formats[index] : formats[^1])).ToArray();
            foreach (var group in columnGroups)
            {
                var named = definition.Groups.Any(rule => rule.Field.Equals(field, StringComparison.OrdinalIgnoreCase) && rule.NameFormula is not null);
                var heading = !named && group.Key is PivotGroupValue { Identity: DateTime date } ? date : group.Key;
                headings.Add(new(Format(heading, heading is DateTime ? definition.GroupKinds.GetValueOrDefault(field) == 4 ? "M/yyyy" : "d" : ""), definition.ValueColumnWidthTwips));
                values.Add(Stack(group, columnFormats));
            }
            if (!grid.SuppressRowGrandTotals)
            {
                headings.Add(new(grid.Appearance!.ColumnTotalCaption, grid.TotalWidth, false, true));
                values.Add(Stack(columnGrouping.Rows, totalFormats));
            }
            if (grid.Templates.Count > 0)
            {
                var summaries = grid.Templates.OrderBy(t => t.Summary).ToArray();
                if (summaries.Length != definition.Measures.Count || summaries.Where((t, i) => t.Summary != i || t.Axis != 216).Any()
                    || !grid.SuppressRowGrandTotals || grid.RowTotalLabelStyle?.Suppressed != true)
                    throw new InvalidDataException("Invalid positioned column summary templates.");
                var inset = Math.Max(0, summaries[0].Left - grid.PaddingX);
                if (inset > 0) headings.Insert(0, new("", inset, true));
                var body = new List<ReportTabularRow>();
                var styles = new List<IReadOnlyList<ReportNativeCrossTabCellStyle?>>();
                var heights = new List<int>();
                for (var i = 0; i < summaries.Length; i++)
                {
                    var cell = summaries[i];
                    var cells = values.Select(stack => cell.Style.Suppressed ? "" : stack[i]).ToList();
                    if (inset > 0) cells.Insert(0, "");
                    body.Add(new(cells));
                    styles.Add(headings.Select(col => col.IsRowHeader ? null : cell.Style).ToArray());
                    heights.Add(i + 1 < summaries.Length ? summaries[i + 1].Top - cell.Top : cell.Height);
                }
                return new(headings, body, inset > 0 ? 1 : 0) { NativeCrossTab = grid, NativeRowHeights = heights, NativeCellStyles = styles };
            }
            return new(headings, [new(values.Select(lines => string.Join("\n", lines)).ToArray(), true)], 0) { NativeCrossTab = grid };
        }
        var grouping = new ReportAnalysisGrouping(definition, snapshot.Rows.Select(row => new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase)));
        var rows = grouping.Rows;
        var columns = rows.Select(row => System.Text.Json.JsonSerializer.Serialize(definition.ColumnFields.Select(field => grouping.Value(row, field)))).Distinct().Take(257).Count();
        if (columns > 256) throw new InvalidDataException("Cross-tab exceeds 256 column groups.");
        var groups = rows.Select(row => System.Text.Json.JsonSerializer.Serialize(definition.RowFields.Select(field => grouping.Value(row, field)))).Distinct().Count();
        if ((long)Math.Max(1, groups) * (columns + 1) * definition.Measures.Count > 2000000)
            throw new InvalidDataException("Cross-tab exceeds two million cells.");
        if (definition.RowRanking is { } rank)
        {
            if (rank.OthersCaption is null) return RankedRows(definition, grouping, rank);
            grouping.RankWithOthers(definition, rank);
        }
        var measures = new List<PivotValueConfig>();
        for (var index = 0; index < definition.Measures.Count; index++)
        {
            var measure = definition.Measures[index];
            var field = measure.Aggregate == ReportAggregateType.Count ? $"__fx_count_{index}" : measure.Field;
            if (measure.Aggregate == ReportAggregateType.Count)
                foreach (var row in rows) row[field] = row.GetValueOrDefault(measure.Field) is null or DBNull ? 0 : 1;
            if (measure.Aggregate == ReportAggregateType.WeightedAverage)
            {
                field = $"__fx_weighted_{index}";
                foreach (var row in rows)
                    row[field] = row.GetValueOrDefault(measure.Field) is { } value && value is not DBNull
                        && row.GetValueOrDefault(measure.WeightField) is { } weight && weight is not DBNull
                        ? (Convert.ToDecimal(value), Convert.ToDecimal(weight)) : DBNull.Value;
            }
            measures.Add(new() { Field = field, Label = measure.Caption.Length == 0 ? measure.Field : measure.Caption,
                ValueAggregator = measure.Aggregate == ReportAggregateType.WeightedAverage ? Weighted : measure.Aggregate is ReportAggregateType.DistinctCount or ReportAggregateType.Median or ReportAggregateType.Min or ReportAggregateType.Max
                    ? values => ReportValueFormatting.ExtendedAggregate(values, measure.Aggregate) : null,
                Aggregation = measure.Aggregate switch { ReportAggregateType.Average => AggregateType.Average,
                    ReportAggregateType.Min => AggregateType.Min, ReportAggregateType.Max => AggregateType.Max, _ => AggregateType.Sum }, Format = measure.Format });
        }
#pragma warning disable BL0005
        var pivot = new PivotControl<Dictionary<string, object>> { DataSource = rows, RowFields = definition.RowFields,
            GroupValueSelector = grouping.Value,
            ColumnFields = definition.ColumnFields, ValueFields = measures, ShowGrandTotals = definition.ShowTotals,
            ShowSubTotals = definition.ShowTotals, Interactive = false, AllowSorting = false,
            SortDescriptors = definition.DescendingFields.Where(field => definition.RowRanking?.OthersCaption is null || field != definition.RowFields[0])
                .Select(field => new PivotSortDescriptor(field, SortDirection.Descending)).ToArray() };
#pragma warning restore BL0005
        var table = pivot.CreateExportTable(definition.Title, repeatRowLabels: true);
        if (definition.NativeCrossTab is { RowLabelsOnly: true } labels)
        {
            var visible = table.Rows.Where(row => !row.IsBold).Select(row => Format(row.Values[0], ""))
                .Where(label => label.Length > 0).Select(label => new ReportTabularRow([label])).ToArray();
            return new([new("", definition.RowHeaderWidthTwips, true)], visible, 0) { NativeCrossTab = labels };
        }
        if (definition.CalculatedMembers.Count > 0 || definition.NativeCrossTab is { Templates.Count: > 0, StackFormats.Length: 0, ParentHeaderHeight: 0 })
            return CreateCalculatedCrossTab(element, snapshot, pivot, table);
        if (definition.NativeCrossTab is { StackFormats.Length: > 0 } stacked)
            return CreateStackedCrossTab(definition, stacked, pivot, table);
        // The pivot prints raw summaries; a percentage summary prints its share of the column total.
        var columnTotals = new Dictionary<int, object?>();
        if (definition.Measures.Any(measure => measure.PercentOfColumnTotal is not null))
            for (var r = 0; r < table.Rows.Count; r++)
            for (var c = definition.RowFields.Count; c < table.Columns.Count; c++)
                if (definition.Measures[(c - definition.RowFields.Count) % definition.Measures.Count] is { PercentOfColumnTotal: not null } percentage)
                    table.Rows[r].Values[c] = FormatSummary(CellValue(definition, pivot, c, pivot.ExportShownValue(r, c), columnTotals), percentage.Format);
        var appearance = definition.NativeCrossTab?.Appearance;
        if (appearance != null && definition.ColumnFields.Count == 0 && definition.RowFields.Count == 1 && definition.Measures.Count == 1 && definition.Cells.Count == 0)
            return new([new("", definition.RowHeaderWidthTwips, true), new(appearance.ColumnTotalCaption, definition.ValueColumnWidthTwips, false, true)],
                table.Rows.Select(row => new ReportTabularRow([row.IsBold ? appearance.RowTotalCaption : Format(row.Values[0], ""), Format(row.Values[1], "")], row.IsBold)).ToArray(), 1) { NativeCrossTab = definition.NativeCrossTab };
        var matrix = new ReportTabularData(table.Columns.Select((c, i) => new ReportTabularColumn(
                appearance is not null && i < definition.RowFields.Count ? "" : appearance is not null && definition.ShowTotals && i == table.Columns.Count - 1
                    ? appearance.ColumnTotalCaption : i < definition.RowFields.Count ? FieldLabel(c.Header) : c.Header,
                i < definition.RowFields.Count ? definition.RowHeaderWidthTwips : definition.ValueColumnWidthTwips, i < definition.RowFields.Count, definition.ShowTotals && i == table.Columns.Count - 1)).ToArray(),
            table.Rows.Select(row => new ReportTabularRow(row.Values.Select((value, i) => appearance is not null && row.IsBold && i == 0 ? appearance.RowTotalCaption : Format(value, "")).ToArray(), row.IsBold)).ToArray(), definition.RowFields.Count) { NativeCrossTab = definition.NativeCrossTab };
        return matrix.WithCells(element, snapshot, cell => pivot.ExportCellRows(cell.Row, cell.Column, cell.RowSpan, cell.ColumnSpan)).WithoutSuppressedNativeTotals();
    }

    // Project merged row headers onto this horizontal pane; only the pane with the anchor prints its caption.
    private static IReadOnlyList<ReportTableCellFragment> HierarchyCells(IReadOnlyList<ReportTableCellFragment> labels,
        IReadOnlyList<int> indexes, IReadOnlyList<string> values, int row)
    {
        var cells = new List<ReportTableCellFragment>();
        for (var i = 0; i < indexes.Count;)
        {
            var source = indexes[i];
            var label = labels.FirstOrDefault(cell => source >= cell.Column && source < cell.Column + cell.ColumnSpan);
            if (label is null)
            {
                cells.Add(new(i, 1, values[i], null, true, true, row, source));
                i++;
                continue;
            }
            var end = i + 1;
            while (end < indexes.Count && indexes[end] < label.Column + label.ColumnSpan) end++;
            cells.Add(label with { Column = i, ColumnSpan = end - i, Text = source == label.Column ? label.Text : "" });
            i = end;
        }
        return cells;
    }

    private static object Weighted(IEnumerable<object?> values)
    {
        decimal sum = 0, weight = 0;
        foreach (var (v,w) in values.OfType<(decimal,decimal)>()) { sum += v*w; weight += w; }
        return weight == 0 ? DBNull.Value : sum / weight;
    }

    private static ReportTabularData RankedRows(ReportAnalysisDefinition definition, ReportAnalysisGrouping grouping, ReportRowRanking rank)
    {
        var native = definition.NativeCrossTab!;
        var captions = native.Appearance!;
        var field = definition.RowFields.Single();
        var measure = definition.Measures.Single();
        var totals = grouping.Rows.GroupBy(row => grouping.Value(row, field))
            .Select(group => (Key: group.Key, Amount: group.Sum(row => row[measure.Field] is null or DBNull
                ? 0m : Convert.ToDecimal(row[measure.Field], CultureInfo.InvariantCulture))))
            .ToArray();
        var ordered = (rank.Bottom ? totals.OrderBy(pair => pair.Amount) : totals.OrderByDescending(pair => pair.Amount))
            .ThenBy(pair => Format(pair.Key, ""), StringComparer.CurrentCulture).ToArray();
        var count = Math.Min(rank.Count, ordered.Length);
        var total = totals.Sum(pair => pair.Amount);
        // Rows still rank by amount; a percentage summary prints each amount's share of the column total.
        object Share(decimal amount) => measure.PercentOfColumnTotal is null ? amount : Percent(amount, total);
        var rows = ordered.TakeWhile((pair, index) => index < count || rank.WithTies && count > 0 && pair.Amount == ordered[count - 1].Amount)
            .Select(pair => new ReportTabularRow([Format(pair.Key, ""), Format(Share(pair.Amount), measure.Format)])).ToList();
        if (definition.ShowTotals && !native.SuppressColumnGrandTotals)
            rows.Add(new([captions.RowTotalCaption, Format(Share(total), measure.Format)], true));
        return new([new("", definition.RowHeaderWidthTwips, true), new(captions.ColumnTotalCaption, definition.ValueColumnWidthTwips, false, true)],
            rows, 1) { NativeCrossTab = native };
    }

    private ReportTabularData WithoutSuppressedNativeTotals()
    {
        if (NativeCrossTab is not { } native || !native.SuppressColumnGrandTotals && !native.SuppressRowGrandTotals) return this;
        var columns = Enumerable.Range(0, Columns.Count).Where(i => !native.SuppressRowGrandTotals || !Columns[i].IsGrandTotal).ToArray();
        return new(columns.Select(i => Columns[i]).ToArray(), Rows.Where(row => !native.SuppressColumnGrandTotals || !row.IsTotal)
            .Select(row => row with { Cells = columns.Select(i => row.Cells[i]).ToArray() }).ToArray(), RepeatedColumns) { NativeCrossTab = native };
    }

    /// <summary>Narrowest pane <see cref="PaginateColumns"/> accepts (0.25 inch).</summary>
    internal const int MinimumPaneWidthTwips = 360;

    public IReadOnlyList<ReportTablePane> PaginateColumns(int widthTwips, decimal fontSize, int rowHeightTwips, bool keepColumnsTogether = false)
    {
        if (_panes.TryGetValue((widthTwips, fontSize, rowHeightTwips, keepColumnsTogether), out var cached)) return cached;
        if (widthTwips < MinimumPaneWidthTwips || fontSize is <= 0 or > 200) throw new InvalidDataException("The table has no usable printable width or font size.");
        var panes = new List<ReportTablePane>();
        var repeated = Math.Min(RepeatedColumns, Columns.Count);
        var keys = Enumerable.Range(0, repeated).ToList();
        var keyWidth = keys.Sum(i => Columns[i].WidthTwips);
        var keyScale = keyWidth == 0 ? 1d : Math.Min(1d, widthTwips / 2d / keyWidth);
        var start = repeated;
        do
        {
            var indexes = new List<int>(keys);
            var widths = keys.Select(i => Math.Max(1, (int)(Columns[i].WidthTwips * keyScale))).ToList();
            var room = widthTwips - widths.Sum();
            while (start < Columns.Count)
            {
                var natural = Columns[start].WidthTwips;
                var paneLimit = Math.Max(1, widthTwips - widths.Take(repeated).Sum());
                var width = keepColumnsTogether ? natural : Math.Min(natural, paneLimit);
                // Keep Columns Together moves a column that does not fit onto the next pane instead of narrowing it.
                if (width > room && indexes.Count > repeated) break;
                if (keepColumnsTogether && natural > paneLimit && indexes.Count == repeated)
                {
                    indexes.Add(start++); widths.Add(natural); break;
                }
                var placed = Math.Min(width, paneLimit);
                indexes.Add(start++); widths.Add(placed); room -= placed;
            }
            if (indexes.Count == 0) break;
            var selected = indexes.Select((column, index) => Columns[column] with { WidthTwips = widths[index] }).ToArray();
            var lineHeight = NativeCrossTab is null ? Math.Max(Math.Max(rowHeightTwips, MinimumLineHeight), (int)Math.Ceiling(fontSize * 28m) + 90) : rowHeightTwips;
            var headers = NativeCrossTab?.RowLabelsOnly == true ? [] : Lines(indexes.Select(i => Columns[i].Caption).ToArray(), -1, true, false);
            if (ParentHeadings is not null && NativeCrossTab is { } native)
                headers = [.. ParentHeaders(indexes, selected, panes.Count, native), .. headers];
            var body = _cells.Count == 0
                ? Rows.SelectMany((row, index) => Lines(indexes.Select(i => i < row.Cells.Count ? row.Cells[i] : "").ToArray(), index, false, row.IsTotal)).ToArray()
                : LayoutCells(indexes, selected, panes.Count, fontSize, lineHeight);
            panes.Add(new(headers, body));
            if (panes.Count > 512) throw new InvalidDataException("Table exceeds 512 horizontal panes.");

            ReportTableFragment[] Lines(string[] values, int row, bool header, bool total)
            {
                var lines = values.Select((value, index) => NativeCrossTab is null ? Wrap(value, selected[index].WidthTwips, fontSize) : (IReadOnlyList<string>)new[] { value }).ToArray();
                var count = lines.Select(value => value.Count).DefaultIfEmpty(1).Max();
                return Enumerable.Range(0, count).Select(line => new ReportTableFragment(selected,
                    lines.Select((value, index) => line < value.Count ? value[line]
                        : selected[index].IsRowHeader && value.Count > 0 ? value[0] : "").ToArray(),
                    panes.Count, row, line, header, total, header && NativeCrossTab is { HeaderHeight: > 0 } native ? native.HeaderHeight
                        : !header && NativeRowHeights?.ElementAtOrDefault(row) is > 0 and var nativeHeight ? nativeHeight : lineHeight)
                    { NativeCrossTab = NativeCrossTab,
                        LayoutCells = !header && NativeRowLabelCells is not null ? HierarchyCells(NativeRowLabelCells[row], indexes, values, row) : null,
                        IsGrandTotalRow = !header && (NativeGrandTotalRows?.ElementAtOrDefault(row) ?? total),
                        IsLastRow = !header && row == Rows.Count - 1,
                        StackFills = !header && StackBackgrounds is not null ? indexes.Select(i => StackBackgrounds[row][i]).ToArray() : null,
                        CellStyles = (header ? NativeHeaderStyles : NativeCellStyles?.ElementAtOrDefault(row)) is { } styles
                        ? indexes.Select(i => styles.ElementAtOrDefault(i)).ToArray() : null }).ToArray();
            }
        } while (start < Columns.Count);
        return _panes[(widthTwips, fontSize, rowHeightTwips, keepColumnsTogether)] = panes;
    }

    private static string Format(object? value, string format) => value switch
    {
        null or DBNull => "", IFormattable formattable => formattable.ToString(format, CultureInfo.CurrentCulture) ?? "",
        _ => value.ToString() ?? ""
    };

    private static string FieldLabel(string field)
    {
        var name = field.Trim('{', '}');
        return name[(name.LastIndexOf('.') + 1)..].TrimStart('@', '?');
    }

    // Conservative, deterministic cells use explicit lines in both viewer and export. This avoids
    // browser-dependent extra wrapping after pagination; measured proportional text can be added later.
    private static IReadOnlyList<string> Wrap(string value, int width, decimal fontSize)
    {
        var capacity = Math.Max(1m, (width - 120) / (fontSize * 20m));
        var result = new List<string>();
        foreach (var paragraph in value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var current = new StringBuilder(); var used = 0m;
            foreach (var rune in paragraph.EnumerateRunes())
            {
                var length = rune.Value > 127 || rune.Value is 'W' or 'M' or 'w' or 'm' or '@' ? 1.1m
                    : rune.Value is 'i' or 'l' or 'I' or '!' or '.' or ',' or ':' or ';' or ' ' ? 0.4m : 0.75m;
                if (used + length > capacity && current.Length > 0) { result.Add(current.ToString()); current.Clear(); used = 0; }
                current.Append(rune); used += length;
            }
            result.Add(current.ToString());
        }
        return result;
    }
}
