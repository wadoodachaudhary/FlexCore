using System.Data;
using System.Globalization;
using Fx.ControlKit.Grid;

namespace Fx.ControlKit.Reports;

public sealed partial class ReportLayoutSession
{
    private readonly DataTable _flatSourceSchema;
    private sealed record FlatExportColumn(string Reference, string Caption, string Format = "", int WidthTwips = 1440,
        ReportDesignerElement? Element = null, int GroupLevel = -1, string? SourceAlias = null);

    // Record selection and drill selection already ran in the constructor. Printed suppression, group
    // totals and pagination are presentation choices: none can remove or duplicate a source occurrence.
    private GridExportTable CreateFlatDataExport()
    {
        var columns = new List<FlatExportColumn>();
        var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourceColumns = new HashSet<DataColumn>(ReferenceEqualityComparer.Instance);
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var safe = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var fields = _layout.Document.Sections.SelectMany(section => section.Elements)
            .Where(element => element.Kind == "Field" && element.Binding.Length > 0).ToList();
        var authored = fields.GroupBy(element => element.Binding, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var dataFields = _layout.Document.Sections.Where(section => section.Kind is "Detail" or "GroupHeader" or "GroupFooter")
            .SelectMany(section => section.Elements).Where(element => element.Kind == "Field")
            .Select(element => element.Binding).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visual = FlatVisualHeaders();

        for (var level = 0; level < _layout.Document.Groups.Count; level++)
        {
            var reference = _layout.Document.Groups[level].Condition;
            columns.Add(new(reference, AnalyticalCaption(reference), GroupLevel: level));
            if (FlatGroupPreservesValue(level))
            {
                included.Add(reference);
                if (_layout.Bindings.TryGetValue(reference, out var alias) && ResultColumn(_flatSourceSchema, alias) is { } source)
                    sourceColumns.Add(source);
            }
        }

        void Add(string reference, ReportDesignerElement? element = null, string? caption = null, string format = "", int width = 1440)
        {
            reference = reference.Trim();
            if (reference.Length == 0 || IsSpecial(reference) || IsParameter(reference) && !dataFields.Contains(reference)
                || included.Contains(reference)) return;
            if (_layout.GroupNames.TryGetValue(reference, out var condition))
            {
                if (GroupLevel(condition) < 0) Add(condition);
                return;
            }
            if (FlatRowValue(reference, safe, new(StringComparer.OrdinalIgnoreCase)))
            {
                included.Add(reference);
                // A data band can deliberately print a constant UOM or parameter value on each row.
                // Header-only constants remain report furniture, rather than repeated data columns.
                if (!dataFields.Contains(reference) && !FlatHasSource(reference, new(StringComparer.OrdinalIgnoreCase))) return;
                if (_layout.Bindings.TryGetValue(reference, out var alias)
                    && (ResultColumn(_flatSourceSchema, alias) is not { } source || !sourceColumns.Add(source))) return;
                element ??= authored.GetValueOrDefault(reference);
                columns.Add(new(reference, visual.GetValueOrDefault(reference) ?? caption ?? AnalyticalCaption(reference),
                    element?.FormatString ?? format, element?.WidthTwips ?? width, element));
                return;
            }
            if (!expanded.Add(reference)) return;
            // A summary becomes its measure inputs; a counter or page-dependent expression becomes
            // its record inputs. Never repeat a printed total once for every record in a spreadsheet.
            if (_layout.Summaries.TryGetValue(reference, out var summary) || _layout.RunningTotals.TryGetValue(reference, out summary))
            {
                Add(summary.Field); Add(summary.WeightField); Add(summary.Evaluation.Field); Add(summary.Reset.Field);
                foreach (var formula in new[] { summary.Evaluation.Formula, summary.Reset.Formula })
                    if (formula is not null) foreach (var input in formula.References) Add(input);
            }
            if (_layout.Formulas.TryGetValue(reference, out var formulaValue))
            {
                foreach (var input in formulaValue.References) Add(input);
                // A getter can have no field references of its own. Recover the main report's inputs
                // from its writers, without evaluating shared variables left by the last printed group.
                foreach (var writer in _layout.Formulas.Where(pair => pair.Value.AssignedVariables.Intersect(formulaValue.ReadVariables).Any()))
                    Add(writer.Key);
            }
            else if (_layout.FormulaErrors.ContainsKey(reference))
            {
                var source = _layout.Document.Fields.FirstOrDefault(field => field.Reference.Equals(reference, StringComparison.OrdinalIgnoreCase));
                if (source is not null && source.Expression.Length > 0)
                {
                    // An unsupported formula cannot prevent the bound source columns below from exporting.
                    IReadOnlyList<string> inputs;
                    try { inputs = CrystalFormula.ReadFieldReferences(source.Expression, source.Syntax); }
                    catch (Exception error) when (error is InvalidDataException or NotSupportedException) { inputs = []; }
                    foreach (var input in inputs) Add(input);
                }
            }
        }

        // Named/period/Others group labels are useful context but do not replace a source key.
        foreach (var group in _layout.Document.Groups) Add(group.Condition);
        var ordered = _layout.UseVisualExportHeaders
            ? _layout.Document.Sections.Where(section => section.Kind == "Detail").SelectMany(section => section.Elements)
                .Where(element => element.Kind == "Field").OrderBy(element => element.LeftTwips).Concat(fields)
            : fields;
        foreach (var element in ordered) Add(element.Binding, element);
        foreach (var element in _layout.Document.Sections.SelectMany(section => section.Elements))
        {
            foreach (var run in element.Visual.Runs) Add(run.Binding);
            if (element.Analysis is not { } analysis) continue;
            ReportAnalysisDefinition[] definitions;
            try { definitions = analysis.Tree().ToArray(); }
            catch (InvalidDataException) { definitions = [analysis]; }
            foreach (var definition in definitions)
            {
                foreach (var reference in definition.RowFields.Concat(definition.ColumnFields)) Add(reference);
                Add(definition.CategoryField); Add(definition.SeriesField);
                foreach (var column in definition.TableColumns)
                    Add(column.Field, caption: string.IsNullOrWhiteSpace(column.Caption) ? null : column.Caption,
                        format: column.Format, width: column.WidthTwips);
                foreach (var measure in definition.Measures)
                {
                    var format = measure.PercentOfColumnTotal is null
                        && measure.Aggregate is not (ReportAggregateType.Count or ReportAggregateType.DistinctCount or ReportAggregateType.Percent)
                        ? measure.Format : "";
                    Add(measure.Field, format: format, width: definition.ValueColumnWidthTwips);
                    Add(measure.WeightField);
                }
            }
        }
        // Retain the remaining query inputs too: keys and the operands behind formulas are useful
        // for filtering or recalculating this table even when the printed report never displays them.
        foreach (var reference in _layout.Bindings.Keys) Add(reference);
        // Keep unmapped query columns too, including the schema of an empty result. Inline child
        // queries remain separate datasets; joining them here would multiply the main source records.
        foreach (DataColumn column in _flatSourceSchema.Columns)
            if (sourceColumns.Add(column))
                columns.Add(new(column.ColumnName, AnalyticalCaption(column.ColumnName), SourceAlias: column.ColumnName));

        var table = new GridExportTable { Title = _layout.Document.Title, SheetName = _layout.Document.Title };
        var captions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            var caption = column.Caption;
            for (var suffix = 2; !captions.Add(caption); suffix++) caption = $"{column.Caption} ({suffix})";
            table.Columns.Add(new(caption, column.Format, width: Math.Max(100, column.WidthTwips / 15d))
            {
                Field = column.GroupLevel >= 0 && !FlatGroupPreservesValue(column.GroupLevel)
                    ? "Group: " + column.Reference : column.Reference
            });
        }
        for (var index = 0; index < _rows.Length; index++)
        {
            var row = new GridExportRow();
            foreach (var column in columns)
            {
                var cell = FlatCell(column, index);
                row.Values.Add(cell.Text); row.XlsxValues.Add(cell.Value); row.XlsxFormats.Add(cell.Format);
            }
            table.Rows.Add(row);
        }
        return table;
    }

    private Dictionary<string, string> FlatVisualHeaders()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!_layout.UseVisualExportHeaders) return headers;
        var fields = _layout.Document.Sections.Where(section => section.Kind == "Detail").SelectMany(section => section.Elements)
            .Where(element => element.Kind == "Field" && !IsSpecial(element.Binding)).DistinctBy(element => element.Binding)
            .OrderBy(element => element.LeftTwips).ToArray();
        var headings = _layout.Document.Sections.Where(section => section.Kind is "ReportHeader" or "PageHeader")
            .SelectMany(section => section.Elements).Where(element => element.Kind == "FieldHeading" && !element.IsSuppressed)
            .OrderBy(element => element.LeftTwips).ToArray();
        if (headings.Length == fields.Length && headings.Select(element => element.SectionId).Distinct().Count() == 1)
            for (var index = 0; index < fields.Length; index++) headers[fields[index].Binding] = headings[index].Text;
        return headers;
    }

    private bool FlatRowValue(string reference, Dictionary<string, bool> cache, HashSet<string> visiting)
    {
        if (cache.TryGetValue(reference, out var value)) return value;
        if (_layout.Bindings.ContainsKey(reference)) return true;
        if (IsParameter(reference)) return true;
        if (!visiting.Add(reference)) return false;
        try
        {
            return cache[reference] = _layout.Formulas.TryGetValue(reference, out var formula)
                && FlatRowFormula(formula) && formula.References.All(input => FlatRowValue(input, cache, visiting));
        }
        finally { visiting.Remove(reference); }
    }

    private static bool FlatRowFormula(CrystalFormula formula) => !formula.UsesPersistentVariables && !formula.UsesPageContext
        && !formula.UsesRecordContext && !formula.UsesGridContext && !formula.UsesAggregates && !formula.RequiresPrintPass
        && formula.UnknownSymbols.Count == 0 && formula.CustomFunctions.Count == 0;

    private bool FlatHasSource(string reference, HashSet<string> visiting)
    {
        if (_layout.Bindings.ContainsKey(reference)) return true;
        return visiting.Add(reference) && _layout.Formulas.TryGetValue(reference, out var formula)
            && formula.References.Any(input => FlatHasSource(input, visiting));
    }

    private bool FlatGroupPreservesValue(int level) => Options(level) is not { NameFormula: not null }
        && Options(level) is not { NameFormulaError.Length: > 0 } && Options(level)?.SpecifiedOrder != true
        && (Options(level)?.ConditionKind ?? 0) == 0 && !_others.ContainsKey(level)
        && ReferenceType(_layout.Document.Groups[level].Condition)?.BaseType is not (CrystalBaseType.Date or CrystalBaseType.DateTime or CrystalBaseType.Time);

    // A formula that fails on one record exports the error text in that cell, as a printed field does, and never cancels
    // the export. Unprinted helper formulas (summary inputs, measures, variable writers) take this path as well.
    private AnalyticalExportCell FlatCell(FlatExportColumn column, int row)
    {
        try { return FlatCellValue(column, row); }
        catch (Exception ex) when (IsFormulaFailure(ex))
        {
            _diagnostics.Add($"{column.Reference}: {ex.Message}");
            var text = "[Formula error: " + column.Reference + "]";
            return new(text, text, null);
        }
    }

    // What a report formula throws on a record it cannot be calculated for.
    private static bool IsFormulaFailure(Exception error) => error is FormatException or InvalidDataException or InvalidCastException
        or ArithmeticException or NotSupportedException or ArgumentException;

    private AnalyticalExportCell FlatCellValue(FlatExportColumn column, int row)
    {
        var alias = column.SourceAlias ?? _layout.Bindings.GetValueOrDefault(column.Reference);
        var source = alias is null ? null : ResultColumn(_rows[row].Table, alias);
        var raw = source is null ? null : _rows[row][source];
        // Database NULL-to-default is a report calculation option. The source column still exports NULL.
        if (source is not null && raw is DBNull && (column.GroupLevel < 0 || FlatGroupPreservesValue(column.GroupLevel)))
            return new("", null, column.Format);
        if (column.GroupLevel >= 0)
        {
            // Case-insensitive or trailing-space group comparison must not replace an individual
            // source key with the first caption in its group.
            if (FlatGroupPreservesValue(column.GroupLevel))
                return AnalyticalCell(new(column.Reference, column.Caption, column.Format, column.WidthTwips),
                    source is null ? Value(column.Reference, row) : raw);
            var naming = Options(column.GroupLevel)?.NameFormula;
            var safeName = naming is null || FlatRowFormula(naming)
                && naming.References.All(input => FlatRowValue(input, new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase)));
            var value = safeName ? GroupNameOrKey(column.GroupLevel, row) : raw ?? Value(column.Reference, row);
            var (date, kind) = safeName ? GroupPeriodDate(column.GroupLevel, row) : ((DateTime?)null, 0);
            return new(value is null or DBNull ? "" : Convert.ToString(value, CultureInfo.CurrentCulture) ?? "",
                date ?? (value is DBNull ? null : value), date is null ? null : GroupDateExportFormat(kind));
        }
        if (column.Element is { } element)
        {
            var cell = ExportCell(element, row);
            return new(cell.Text, source is null ? cell.Value is DBNull ? null : cell.Value : raw, cell.Format);
        }
        return AnalyticalCell(new(column.Reference, column.Caption, column.Format, column.WidthTwips), source is null ? Value(column.Reference, row) : raw);
    }
}
