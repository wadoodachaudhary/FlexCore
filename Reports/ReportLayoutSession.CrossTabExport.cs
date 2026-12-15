using System.Globalization;
using Fx.ControlKit.Excel;
using Fx.ControlKit.Grid;

namespace Fx.ControlKit.Reports;

public sealed partial class ReportLayoutSession
{
    private bool? _hasCrossTabExport;

    /// <summary>Whether the report has a visible cross-tab, which the Excel export turns into a native PivotTable beside the
    /// complete Data worksheet when Excel can hold it (<see cref="TryCreatePivotTableExport"/>). The bands are fixed once the
    /// session is built, so they are searched once.</summary>
    public bool HasCrossTabExport => _hasCrossTabExport ??= CrossTabItems().Any();

    private IEnumerable<Item> CrossTabItems() => _bands.Where(band => !band.Suppressed && !band.EvaluationOnly && !band.RepeatedHeader)
        .SelectMany(band => band.Items).Where(item => item.Owner == this && item.Element.Kind == "CrossTab"
            && !item.Element.IsSuppressed && item.Element.Analysis is not null);

    /// <summary>One native Excel PivotTable backed by every selected source record and all flat export fields.
    /// The first visible cross-tab supplies the initial arrangement; repeated group instances and other cross-tabs
    /// do not create extra worksheets. Report groups through its scope are leading row fields. Printed ranking,
    /// suppression and pagination never remove source records from the Data worksheet or pivot cache.
    /// Throws <see cref="NotSupportedException"/> with the reason when a PivotTable cannot show the cross-tab.</summary>
    public XlsxPivotTable CreatePivotTableExport() =>
        TryCreatePivotTableExport(out var reason) ?? throw new NotSupportedException(reason);

    /// <summary><see cref="CreatePivotTableExport"/>, or null with a short <paramref name="reason"/> when a PivotTable
    /// cannot show the cross-tab. The size and text limits of the workbook itself are
    /// <see cref="XlsxWriter.TryWritePivotTable"/>'s.</summary>
    public XlsxPivotTable? TryCreatePivotTableExport(out string? reason)
    {
        var item = CrossTabItems().FirstOrDefault()
            ?? throw new InvalidOperationException("This report has no visible cross-tabs. Use Excel for its flat records.");
        var definition = item.Element.Analysis!;
        reason = PivotDefinitionLimit(definition);
        if (reason is not null) return null;
        var data = CreateDataExport();
        reason = PivotDataLimit(data, definition);
        if (reason is not null || PivotAxisColumns(data, definition, out reason) is not { } axes) return null;
        var rowFields = new List<int>();
        for (var level = 0; level <= PivotScope(definition); level++)
            rowFields.Add(PivotSourceColumn(data, _layout.Document.Groups[level].Condition, groupLabel: true));
        rowFields.AddRange(definition.RowFields.Select(field => axes[field]));
        rowFields = rowFields.Distinct().ToList();
        var columnFields = definition.ColumnFields.Select(field => axes[field]).Distinct().ToList();
        // Excel assigns a cache field to one axis. Retain a duplicate source field only when the authored
        // cross-tab places that same field on both axes; the record count and original field stay intact.
        for (var index = 0; index < columnFields.Count; index++)
            if (rowFields.Contains(columnFields[index]))
                columnFields[index] = CopyPivotColumn(data, columnFields[index]);
        var measures = definition.Measures.Select(measure => PivotMeasure(data, measure)).ToArray();
        var readable = ReportNativeExport.ReadableSpreadsheet(data);
        return new()
        {
            Data = GridExporter.XlsxSheetFor(readable, readable.Rows.Count, index => readable.Rows[index]),
            RowFields = rowFields,
            ColumnFields = columnFields,
            DataFields = measures,
            ShowRowGrandTotals = definition.ShowTotals && definition.ShowRowGrandTotals && definition.NativeCrossTab?.SuppressRowGrandTotals != true,
            ShowColumnGrandTotals = definition.ShowTotals && definition.ShowColumnGrandTotals && definition.NativeCrossTab?.SuppressColumnGrandTotals != true
        };
    }

    private int PivotScope(ReportAnalysisDefinition definition) => definition.GroupScope.Length == 0 ? -1 : GroupLevel(definition.GroupScope);

    // Why a PivotTable cannot show the cross-tab, from its definition alone, or null.
    private string? PivotDefinitionLimit(ReportAnalysisDefinition definition)
    {
        if (definition.Cells.Count > 0 || definition.CalculatedMembers.Count > 0 || definition.AccumulatorVariable.Length > 0
            || definition.GridPrintFormulas().Any())
            return "Excel cannot show this cross-tab's nested or calculated cells.";
        if (definition.GroupScope.Length > 0 && PivotScope(definition) < 0) return "The cross-tab's report group is unavailable.";
        if (definition.Measures.Count == 0) return "The cross-tab has no values to show.";
        foreach (var measure in definition.Measures)
        {
            if (measure.DoNotSummarize) return "Excel cannot show values that are not summarized.";
            if (PivotAggregate(measure.Aggregate) is null)
                return measure.Aggregate switch
                {
                    ReportAggregateType.DistinctCount => "Excel cannot show a distinct count.",
                    ReportAggregateType.Median => "Excel cannot show a median.",
                    ReportAggregateType.WeightedAverage => "Excel cannot show a weighted average.",
                    var aggregate => $"Excel cannot show the {aggregate} summary."
                };
        }
        return null;
    }

    // The same from the exported records: each field must be a column of them, and each shown value one Excel summarizes.
    private string? PivotDataLimit(GridExportTable data, ReportAnalysisDefinition definition)
    {
        var fields = _layout.Document.Groups.Take(PivotScope(definition) + 1).Select(group => (Reference: group.Condition, GroupLabel: true))
            .Concat(definition.RowFields.Concat(definition.ColumnFields).Concat(definition.Measures.Select(measure => measure.Field))
                .Select(field => (Reference: field, GroupLabel: false)));
        foreach (var (reference, groupLabel) in fields)
            if (PivotSourceColumn(data, reference, groupLabel) < 0) return NotPerRecord(reference);
        foreach (var measure in definition.Measures)
        {
            var column = PivotSourceColumn(data, measure.Field);
            if (measure.PercentOfColumnTotal is { } denominator && (definition.Measures.ElementAtOrDefault(denominator) is not { } total
                || total.Aggregate != measure.Aggregate || PivotSourceColumn(data, total.Field) != column))
                return "Excel cannot show one value as a percentage of another.";
            // Excel counts text but leaves it out of every other summary, so its cells would be blank or incomplete.
            if (measure.Aggregate != ReportAggregateType.Count && data.Rows.Any(row => !PivotNumber(row.XlsxValues[column])))
                return "Excel cannot show text as a PivotTable value.";
        }
        return null;
    }

    private static string NotPerRecord(string reference) => $"Excel cannot use {reference}, which is not a value of each record.";

    private static bool PivotNumber(object? value) => value is null or DBNull or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan
        or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static XlsxPivotAggregate? PivotAggregate(ReportAggregateType aggregate) => aggregate switch
    {
        ReportAggregateType.Sum => XlsxPivotAggregate.Sum,
        ReportAggregateType.Count => XlsxPivotAggregate.Count,
        ReportAggregateType.Average => XlsxPivotAggregate.Average,
        ReportAggregateType.Min => XlsxPivotAggregate.Minimum,
        ReportAggregateType.Max => XlsxPivotAggregate.Maximum,
        _ => null
    };

    // Field metadata, rather than captions, maps report references to the flat cache. A named/period
    // group is separate from its raw key, and multiple bindings may point at one query column.
    // -1: the reference is not a value of each record, so the flat table has no column for it.
    private int PivotSourceColumn(GridExportTable data, string reference, bool groupLabel = false)
    {
        if (_layout.GroupNames.TryGetValue(reference, out var condition))
        {
            reference = condition;
            groupLabel = true;
        }
        int Find(string field)
        {
            var exact = data.Columns.FindIndex(column => string.Equals(column.Field, field, StringComparison.Ordinal));
            return exact >= 0 ? exact : data.Columns.FindIndex(column => string.Equals(column.Field, field, StringComparison.OrdinalIgnoreCase));
        }
        var exact = groupLabel ? Find("Group: " + reference) : -1;
        if (exact < 0) exact = Find(reference);
        if (exact >= 0) return exact;
        if (_layout.Bindings.TryGetValue(reference, out var alias) && ResultColumn(_flatSourceSchema, alias) is { } source)
        {
            for (var index = 0; index < data.Columns.Count; index++)
            {
                var field = data.Columns[index].Field;
                if (field is null || field.StartsWith("Group: ", StringComparison.Ordinal)) continue;
                var candidate = _layout.Bindings.GetValueOrDefault(field) ?? field;
                if (ReferenceEquals(ResultColumn(_flatSourceSchema, candidate), source)) return index;
            }
        }
        return -1;
    }

    // Adds a column for each axis the report groups by name, period or formula. Null, with the reason, when the report's
    // group formulas cannot be calculated for each record.
    private Dictionary<string, int>? PivotAxisColumns(GridExportTable data, ReportAnalysisDefinition definition, out string? reason)
    {
        reason = null;
        var fields = definition.RowFields.Concat(definition.ColumnFields).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var columns = fields.ToDictionary(field => field, field => PivotSourceColumn(data, field), StringComparer.OrdinalIgnoreCase);
        var transformed = fields.Where(field => definition.GroupKinds.GetValueOrDefault(field) != 0
            || definition.Groups.Any(group => group.Field.Equals(field, StringComparison.OrdinalIgnoreCase)
                && (group.NameFormula is not null || group.SpecifiedGroups.Count > 0 || group.UnspecifiedValues == 0))).ToArray();
        if (transformed.Length == 0) return columns;
        var groupingDefinition = definition.Clone();
        // A printed specified-group filter must not discard records from an editable Excel pivot.
        foreach (var group in groupingDefinition.Groups)
            if (group.UnspecifiedValues == 1) group.UnspecifiedValues = 2;
        List<Dictionary<string, object>> records;
        ReportAnalysisGrouping grouping;
        try
        {
            var inputs = definition.References.ToDictionary(field => field, field => PivotSourceColumn(data, field), StringComparer.OrdinalIgnoreCase);
            if (inputs.FirstOrDefault(input => input.Value < 0).Key is { } missing)
            {
                reason = NotPerRecord(missing);
                return null;
            }
            records = data.Rows.Select(row => inputs.ToDictionary(pair => pair.Key, pair =>
            {
                var value = row.XlsxValues[pair.Value];
                return definition.GroupKinds.TryGetValue(pair.Key, out var kind) && kind != 0
                    ? AnalyticalPeriod(value, kind) ?? DBNull.Value : value ?? DBNull.Value;
            }, StringComparer.OrdinalIgnoreCase)).ToList();
            grouping = new ReportAnalysisGrouping(groupingDefinition, records);
        }
        catch (Exception error) when (IsFormulaFailure(error))
        {
            reason = "The cross-tab's groups cannot be calculated: " + error.Message;
            return null;
        }
        foreach (var field in transformed)
        {
            var source = data.Columns[columns[field]];
            var index = data.Columns.Count;
            var caption = UniquePivotCaption(data, source.Header + " (Group)");
            var kind = definition.GroupKinds.GetValueOrDefault(field);
            data.Columns.Add(new(caption, source.Format, source.TextAlign, source.Width) { Field = "Cross-tab: " + field });
            for (var rowIndex = 0; rowIndex < data.Rows.Count; rowIndex++)
            {
                var value = grouping.Value(records[rowIndex], field);
                if (value is PivotGroupValue grouped) value = grouped.Identity is DateTime date ? date : grouped.Label;
                if (value is DBNull) value = null;
                var row = data.Rows[rowIndex];
                var format = value is DateTime ? GroupDateExportFormat(kind) : null;
                row.XlsxValues.Add(value); row.XlsxFormats.Add(format);
                row.Values.Add(value is IFormattable formatted ? formatted.ToString(format, CultureInfo.CurrentCulture) : value);
            }
            columns[field] = index;
        }
        return columns;
    }

    private static int CopyPivotColumn(GridExportTable data, int sourceIndex)
    {
        var source = data.Columns[sourceIndex];
        var index = data.Columns.Count;
        data.Columns.Add(new(UniquePivotCaption(data, source.Header + " (Column)"), source.Format, source.TextAlign, source.Width)
        { Field = "Pivot column: " + source.Field });
        foreach (var row in data.Rows)
        {
            row.XlsxValues.Add(row.XlsxValues[sourceIndex]); row.Values.Add(row.Values[sourceIndex]);
            row.XlsxFormats.Add(row.XlsxFormats[sourceIndex]);
        }
        return index;
    }

    private static string UniquePivotCaption(GridExportTable data, string title)
    {
        var caption = title;
        for (var suffix = 2; data.Columns.Any(column => column.Header.Equals(caption, StringComparison.OrdinalIgnoreCase)); suffix++)
            caption = $"{title} ({suffix})";
        return caption;
    }

    private XlsxPivotDataField PivotMeasure(GridExportTable data, ReportAnalysisMeasure measure)
    {
        var showAs = XlsxPivotShowDataAs.Normal;
        var format = GridExporter.ResolveXlsxNumberFormat(measure.Format, 0m);
        if (measure.PercentOfColumnTotal is not null)
        {
            showAs = XlsxPivotShowDataAs.PercentOfColumnTotal;
            format = format?.Contains('%') == true ? format : (format ?? "0.00") + "%";
        }
        return new()
        {
            SourceColumn = PivotSourceColumn(data, measure.Field),
            Caption = measure.Caption.Length > 0 ? measure.Caption : AnalyticalCaption(measure.Field),
            Aggregate = PivotAggregate(measure.Aggregate)!.Value,
            NumberFormat = format,
            ShowDataAs = showAs
        };
    }
}
