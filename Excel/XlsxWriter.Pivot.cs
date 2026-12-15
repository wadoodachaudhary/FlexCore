using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Fx.ControlKit.Excel;

/// <summary>The aggregation functions supported by a worksheet-backed Excel PivotTable.</summary>
public enum XlsxPivotAggregate
{
    Sum, Count, Average, Minimum, Maximum, Product, CountNumbers,
    StandardDeviation, PopulationStandardDeviation, Variance, PopulationVariance
}

public enum XlsxPivotShowDataAs { Normal, PercentOfColumnTotal }

/// <summary>A value field in a native Excel PivotTable. SourceColumn is zero based.</summary>
public sealed class XlsxPivotDataField
{
    public int SourceColumn { get; init; }
    public string Caption { get; init; } = "";
    public XlsxPivotAggregate Aggregate { get; init; } = XlsxPivotAggregate.Sum;
    public string? NumberFormat { get; init; }
    public XlsxPivotShowDataAs ShowDataAs { get; init; }
}

/// <summary>One editable Excel PivotTable backed by a complete, typed source worksheet.
/// Data's first row contains field names. RowFields and ColumnFields contain zero-based source columns.
/// Export does not modify Data. All source fields remain available in Excel's field list.</summary>
public sealed class XlsxPivotTable
{
    public string Name { get; init; } = "PivotTable1";
    public required XlsxSheet Data { get; init; }
    public IReadOnlyList<int> RowFields { get; init; } = [];
    public IReadOnlyList<int> ColumnFields { get; init; } = [];
    public IReadOnlyList<XlsxPivotDataField> DataFields { get; init; } = [];
    /// <summary>Display a total column, aggregating across the columns in each row.</summary>
    public bool ShowRowGrandTotals { get; init; } = true;
    /// <summary>Display a total row, aggregating across the rows in each column.</summary>
    public bool ShowColumnGrandTotals { get; init; } = true;
}

public static partial class XlsxWriter
{
    private static readonly XNamespace PivotNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace PivotRelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string PivotRelBase = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";

    /// <summary>Writes Data first, followed by one native, editable PivotTable on Pivot.
    /// Ordinary Write/WriteWorkbook calls remain flat worksheets and never create pivot parts.
    /// Throws <see cref="NotSupportedException"/> with the reason when Excel cannot hold the PivotTable.</summary>
    public static byte[] WritePivotTable(XlsxPivotTable model) =>
        TryWritePivotTable(model, out var reason) ?? throw new NotSupportedException(reason);

    /// <summary><see cref="WritePivotTable(XlsxPivotTable)"/>, or null with a short <paramref name="reason"/> when the
    /// source is past a limit of the PivotTable: its size, or the length of a text. That is known before anything is
    /// written. A model that is itself wrong still throws.</summary>
    public static byte[]? TryWritePivotTable(XlsxPivotTable model, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(model);
        var state = new NativePivotState(model);
        reason = state.Limit;
        if (reason is not null) return null;
        using var destination = new MemoryStream();
        WriteWorkbook(destination, [state.DataSheet, state.PivotSheet]);
        using (var zip = new ZipArchive(destination, ZipArchiveMode.Update, leaveOpen: true))
            state.WriteParts(zip);
        return destination.ToArray();
    }

    public static void WritePivotTable(Stream destination, XlsxPivotTable model)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Write(WritePivotTable(model));
    }

    // SpreadsheetML uses separate cache, layout and displayed-cell parts. Keep their shared
    // field/item indices together so opening the workbook does not depend on a refresh.
    private sealed class NativePivotState
    {
        private readonly XlsxPivotTable _model;
        private readonly string[] _headers;
        private readonly string?[] _sourceFormats;
        private readonly List<PivotCacheValue>[] _items;
        private readonly List<int[]> _records = [];
        private readonly List<int[]> _rowKeys = [];
        private readonly List<int[]> _columnKeys = [];
        private readonly Dictionary<string, int> _rowIndex = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _columnIndex = new(StringComparer.Ordinal);
        private readonly Dictionary<(int Row, int Column, int Measure), PivotAccumulator> _cells = [];
        private readonly string[] _captions;
        private readonly int _rowWidth;
        private readonly int _headerHeight;
        private readonly bool _totalRow;
        private readonly bool _totalColumn;
        private readonly int _displayColumns;
        private readonly int _displayRows;
        private const string TooLarge = "Excel cannot hold a PivotTable this large.";
        public XlsxSheet DataSheet { get; }
        public XlsxSheet PivotSheet { get; } = new();
        /// <summary>The limit the source is past, or null. The records after it are not read, and there is no PivotSheet.</summary>
        public string? Limit { get; }

        public NativePivotState(XlsxPivotTable model)
        {
            _model = model;
            ArgumentNullException.ThrowIfNull(model.Data);
            if (model.Data.RowCount == 0 || model.Data.RowAt(0).Count == 0)
                throw new ArgumentException("A PivotTable requires a source header row.", nameof(model));
            if (model.Data.RowCount > SheetRowLimit) Limit = TooLarge;
            var header = model.Data.RowAt(0);
            _headers = UniquePivotNames(header.Select((cell, index) => Convert.ToString(cell.Value, CultureInfo.InvariantCulture)
                ?? "Column " + (index + 1).ToString(CultureInfo.InvariantCulture)));
            if (_headers.Length > 16_384) Limit = TooLarge;
            _sourceFormats = new string?[_headers.Length];
            if (model.DataFields.Count == 0)
                throw new ArgumentException("A PivotTable requires at least one value field.", nameof(model));
            var dimensions = model.RowFields.Concat(model.ColumnFields).ToArray();
            if (dimensions.Distinct().Count() != dimensions.Length)
                throw new ArgumentException("A source field cannot appear more than once on the row and column axes.", nameof(model));
            if (dimensions.Concat(model.DataFields.Select(field => field.SourceColumn)).Any(field => field < 0 || field >= _headers.Length))
                throw new ArgumentException("A PivotTable field is outside the source column range.", nameof(model));
            if (model.DataFields.Any(field => !Enum.IsDefined(field.Aggregate) || !Enum.IsDefined(field.ShowDataAs)))
                throw new ArgumentException("Unsupported PivotTable value calculation.", nameof(model));
            var sourceNames = new HashSet<string>(_headers, StringComparer.OrdinalIgnoreCase);
            _captions = UniquePivotNames(model.DataFields.Select(field =>
            {
                var caption = string.IsNullOrWhiteSpace(field.Caption) ? _headers[field.SourceColumn] : field.Caption.Trim();
                return sourceNames.Contains(caption) ? PivotAggregateCaption(field.Aggregate) + " of " + caption : caption;
            }), _headers);
            _items = Enumerable.Range(0, _headers.Length).Select(_ => new List<PivotCacheValue>()).ToArray();
            var indices = _items.Select(_ => new Dictionary<PivotCacheValue, int>(PivotCacheValueComparer.Instance)).ToArray();
            DataSheet = new XlsxSheet { Name = "Data" };
            DataSheet.Rows.Add(_headers.Select(name => new XlsxCell { Value = name, Bold = true }).ToList());
            foreach (var width in model.Data.ColumnWidths) DataSheet.ColumnWidths[width.Key] = width.Value;
            for (var rowNumber = 1; rowNumber < model.Data.RowCount && Limit is null; rowNumber++)
            {
                var row = model.Data.RowAt(rowNumber);
                if (row.Count > _headers.Length)
                    throw new ArgumentException("A PivotTable source record has more cells than its header.", nameof(model));
                var record = new int[_headers.Length];
                var source = new List<XlsxCell>(_headers.Length);
                for (var column = 0; column < _headers.Length; column++)
                {
                    var cell = column < row.Count ? row[column] ?? new XlsxCell() : new XlsxCell();
                    if (!string.IsNullOrEmpty(cell.Formula))
                        throw new NotSupportedException("PivotTable source cells must contain evaluated values, not worksheet formulas.");
                    var value = PivotCacheValue.From(cell.Value);
                    if (value.Kind == 's' && value.Text.Length > CellTextLimit)
                        Limit = "Excel cannot hold text longer than 32,767 characters in a PivotTable.";
                    _sourceFormats[column] ??= cell.NumberFormat ?? cell.Value switch
                    {
                        DateTime or DateTimeOffset or DateOnly => "yyyy-mm-dd",
                        TimeOnly => "hh:mm:ss", TimeSpan => "[h]:mm:ss", _ => null
                    };
                    if (!indices[column].TryGetValue(value, out var item))
                    {
                        item = _items[column].Count;
                        indices[column].Add(value, item);
                        _items[column].Add(value);
                    }
                    record[column] = item;
                    var copy = cell.Copy();
                    // A refresh rebuilds the cache from this cell, so a value the cache holds as blank is blank here too.
                    if (value.Kind == 'm') copy.Value = null;
                    source.Add(copy);
                }
                _records.Add(record);
                DataSheet.Rows.Add(source);
                var r = AddAxisKey(_rowKeys, _rowIndex, model.RowFields.Select(field => record[field]).ToArray());
                var c = AddAxisKey(_columnKeys, _columnIndex, model.ColumnFields.Select(field => record[field]).ToArray());
                for (var measure = 0; measure < model.DataFields.Count; measure++)
                {
                    var value = _items[model.DataFields[measure].SourceColumn][record[model.DataFields[measure].SourceColumn]];
                    Accumulate(r, c, measure, value);
                    Accumulate(r, -1, measure, value);
                    Accumulate(-1, c, measure, value);
                    Accumulate(-1, -1, measure, value);
                }
            }
            OrderAxes();
            // Even an empty source has a usable native layout and a refreshable source range.
            if (_rowKeys.Count == 0) AddAxisKey(_rowKeys, _rowIndex, []);
            if (_columnKeys.Count == 0) AddAxisKey(_columnKeys, _columnIndex, []);
            _rowWidth = Math.Max(1, model.RowFields.Count);
            _headerHeight = Math.Max(1, model.ColumnFields.Count + (model.DataFields.Count > 1 ? 1 : 0));
            _totalRow = model.ShowColumnGrandTotals && model.RowFields.Count > 0 && _records.Count > 0;
            _totalColumn = model.ShowRowGrandTotals && model.ColumnFields.Count > 0 && _records.Count > 0;
            _displayColumns = _rowWidth + (_columnKeys.Count + (_totalColumn ? 1 : 0)) * model.DataFields.Count;
            _displayRows = _headerHeight + _rowKeys.Count + (_totalRow ? 1 : 0);
            if (_displayColumns > 16_384 || _displayRows > SheetRowLimit || (long)_displayColumns * _displayRows > 2_000_000) Limit ??= TooLarge;
            if (Limit is null) PivotSheet = BuildDisplay();
        }

        private void OrderAxes()
        {
            var rows = Order(_rowKeys);
            var columns = Order(_columnKeys);
            var cells = _cells.Select(pair => (Key: (Row: pair.Key.Row < 0 ? -1 : rows[pair.Key.Row],
                Column: pair.Key.Column < 0 ? -1 : columns[pair.Key.Column], pair.Key.Measure), pair.Value)).ToArray();
            _cells.Clear();
            foreach (var cell in cells) _cells.Add(cell.Key, cell.Value);

            // Manual field order follows first occurrence, but children of the same
            // parent must stay adjacent for Excel's hierarchical axes.
            static int[] Order(List<int[]> keys)
            {
                var ordered = Enumerable.Range(0, keys.Count).OrderBy(index => keys[index], PivotAxisComparer.Instance).ToArray();
                var result = new int[keys.Count];
                var copy = keys.ToArray();
                for (var index = 0; index < ordered.Length; index++)
                {
                    keys[index] = copy[ordered[index]];
                    result[ordered[index]] = index;
                }
                return result;
            }
        }

        private void Accumulate(int row, int column, int measure, PivotCacheValue value)
        {
            var key = (row, column, measure);
            if (!_cells.TryGetValue(key, out var accumulator)) _cells[key] = accumulator = new();
            accumulator.Add(value);
        }

        private object? Result(int row, int column, int measure)
        {
            var field = _model.DataFields[measure];
            if (!_cells.TryGetValue((row, column, measure), out var accumulator)) return null;
            var value = accumulator.Result(field.Aggregate);
            if (field.ShowDataAs == XlsxPivotShowDataAs.PercentOfColumnTotal && value is not null)
            {
                var total = _cells.GetValueOrDefault((-1, column, measure))?.Result(field.Aggregate);
                value = total is null or 0 ? null : value / total;
            }
            return value == 0 ? 0d : value; // never -0
        }

        private XlsxSheet BuildDisplay()
        {
            var sheet = new XlsxSheet { Name = "Pivot" };
            for (var r = 0; r < _displayRows; r++)
                sheet.Rows.Add(Enumerable.Range(0, _displayColumns).Select(_ => new XlsxCell()).ToList());
            for (var field = 0; field < _model.RowFields.Count; field++)
                Set(_headerHeight - 1, field, _headers[_model.RowFields[field]], bold: true);
            if (_model.RowFields.Count == 0) Set(_headerHeight - 1, 0, _model.DataFields.Count == 1 ? _captions[0] : "Values", bold: true);
            for (var c = 0; c < _columnKeys.Count + (_totalColumn ? 1 : 0); c++)
            {
                var grand = c == _columnKeys.Count;
                for (var measure = 0; measure < _model.DataFields.Count; measure++)
                {
                    var column = _rowWidth + c * _model.DataFields.Count + measure;
                    for (var axis = 0; axis < _model.ColumnFields.Count; axis++)
                        Set(axis, column, grand ? (axis == 0 ? "Grand Total" : null)
                            : AxisValue(_model.ColumnFields, _columnKeys[c], axis), bold: true,
                            format: grand ? null : _sourceFormats[_model.ColumnFields[axis]]);
                    if (_model.DataFields.Count > 1 || _model.ColumnFields.Count == 0)
                        Set(_headerHeight - 1, column, _captions[measure], bold: true);
                    for (var r = 0; r < _rowKeys.Count + (_totalRow ? 1 : 0); r++)
                    {
                        var rowGrand = r == _rowKeys.Count;
                        var field = _model.DataFields[measure];
                        Set(_headerHeight + r, column, Result(rowGrand ? -1 : r, grand ? -1 : c, measure),
                            rowGrand || grand, field.ShowDataAs == XlsxPivotShowDataAs.PercentOfColumnTotal ? "0.00%" : field.NumberFormat);
                    }
                }
            }
            for (var r = 0; r < _rowKeys.Count; r++)
                if (_model.RowFields.Count == 0) Set(_headerHeight + r, 0, "Total", bold: true);
                else for (var field = 0; field < _model.RowFields.Count; field++)
                    Set(_headerHeight + r, field, AxisValue(_model.RowFields, _rowKeys[r], field),
                        format: _sourceFormats[_model.RowFields[field]]);
            if (_totalRow) Set(_displayRows - 1, 0, "Grand Total", bold: true);
            for (var column = 0; column < _displayColumns; column++)
            {
                var longest = sheet.Rows.Select(row => Convert.ToString(row[column].Value, CultureInfo.InvariantCulture)?.Length ?? 0).Max();
                var sourceWidth = column < _model.RowFields.Count
                    ? DataSheet.ColumnWidths.GetValueOrDefault(_model.RowFields[column], 0) : 0;
                sheet.ColumnWidths[column] = column < _rowWidth ? Math.Clamp(Math.Max(sourceWidth, longest + 2), 14, 45)
                    : Math.Clamp(longest + 2, 16, 32);
            }
            return sheet;

            void Set(int row, int column, object? value, bool bold = false, string? format = null)
            {
                sheet.Rows[row][column] = new() { Value = value, Bold = bold, NumberFormat = format,
                    FillHex = bold ? "E7E6E6" : null, Align = column >= _rowWidth ? XlsxAlign.Right : XlsxAlign.Left };
            }
        }

        private object? AxisValue(IReadOnlyList<int> fields, int[] values, int axis) => axis >= values.Length
            ? null : _items[fields[axis]][values[axis]].DisplayValue;

        public void WriteParts(ZipArchive zip)
        {
            var workbook = ReadPivotPart(zip, "xl/workbook.xml");
            workbook.Root!.Add(new XElement(PivotNs + "pivotCaches", new XElement(PivotNs + "pivotCache",
                new XAttribute("cacheId", 1), new XAttribute(PivotRelNs + "id", "rIdPivotCache1"))));
            ReplacePivotPart(zip, "xl/workbook.xml", workbook);
            AddRelationship(zip, "xl/_rels/workbook.xml.rels", "rIdPivotCache1", "pivotCacheDefinition", "pivotCache/pivotCacheDefinition1.xml");
            // A worksheet owns PivotTable parts through package relationships. Unlike
            // ordinary Excel tables, there is no pivotTableParts worksheet element.
            AddRelationship(zip, "xl/worksheets/_rels/sheet2.xml.rels", "rIdPivot1", "pivotTable", "../pivotTables/pivotTable1.xml");
            AddRelationship(zip, "xl/pivotTables/_rels/pivotTable1.xml.rels", "rIdCache1", "pivotCacheDefinition", "../pivotCache/pivotCacheDefinition1.xml");
            AddRelationship(zip, "xl/pivotCache/_rels/pivotCacheDefinition1.xml.rels", "rIdRecords1", "pivotCacheRecords", "pivotCacheRecords1.xml");
            var styles = ReadPivotPart(zip, "xl/styles.xml");
            var formats = _model.DataFields.Select(field => EnsurePivotFormat(styles,
                field.ShowDataAs == XlsxPivotShowDataAs.PercentOfColumnTotal ? "0.00%" : field.NumberFormat)).ToArray();
            var sourceFormats = _sourceFormats.Select(format => EnsurePivotFormat(styles, format)).ToArray();
            ReplacePivotPart(zip, "xl/styles.xml", styles);
            ReplacePivotPart(zip, "xl/pivotCache/pivotCacheDefinition1.xml", CacheDefinition(sourceFormats));
            ReplacePivotPart(zip, "xl/pivotCache/pivotCacheRecords1.xml", CacheRecords());
            ReplacePivotPart(zip, "xl/pivotTables/pivotTable1.xml", TableDefinition(formats, sourceFormats));
            var types = ReadPivotPart(zip, "[Content_Types].xml");
            foreach (var (part, type) in new[] { ("pivotTables/pivotTable1.xml", "pivotTable"),
                         ("pivotCache/pivotCacheDefinition1.xml", "pivotCacheDefinition"), ("pivotCache/pivotCacheRecords1.xml", "pivotCacheRecords") })
                types.Root!.Add(new XElement(types.Root.Name.Namespace + "Override", new XAttribute("PartName", "/xl/" + part),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml." + type + "+xml")));
            ReplacePivotPart(zip, "[Content_Types].xml", types);
        }

        private XDocument CacheDefinition(int[] formats)
        {
            var fields = new XElement(PivotNs + "cacheFields", new XAttribute("count", _headers.Length));
            for (var column = 0; column < _headers.Length; column++)
            {
                var values = _items[column];
                var types = values.Where(value => value.Kind != 'm').Select(value => value.Kind == 'b' ? 's' : value.Kind).Distinct().ToArray();
                var shared = new XElement(PivotNs + "sharedItems", new XAttribute("count", values.Count),
                    new XAttribute("containsBlank", values.Any(value => value.Kind == 'm') ? 1 : 0),
                    new XAttribute("containsString", types.Contains('s') ? 1 : 0),
                    new XAttribute("containsNumber", types.Contains('n') ? 1 : 0),
                    new XAttribute("containsDate", types.Contains('d') ? 1 : 0),
                    new XAttribute("containsNonDate", values.Any(value => value.Kind != 'd') ? 1 : 0),
                    new XAttribute("containsMixedTypes", types.Length > 1 ? 1 : 0),
                    new XAttribute("containsSemiMixedTypes", values.Any(value => value.Kind is 's' or 'b' or 'm') ? 1 : 0),
                    new XAttribute("longText", values.Any(value => value.Kind == 's' && value.Text.Length > 255) ? 1 : 0));
                if (types.Contains('n')) shared.Add(new XAttribute("containsInteger", values.Where(value => value.Kind == 'n').All(value => value.Number % 1 == 0) ? 1 : 0));
                foreach (var value in values) shared.Add(value.Xml());
                fields.Add(new XElement(PivotNs + "cacheField", new XAttribute("name", PivotString(_headers[column])), new XAttribute("numFmtId", formats[column]), shared));
            }
            return PivotDocument(new XElement(PivotNs + "pivotCacheDefinition", new XAttribute(PivotRelNs + "id", "rIdRecords1"),
                new XAttribute("saveData", 1), new XAttribute("enableRefresh", 1), new XAttribute("refreshOnLoad", 0),
                new XAttribute("createdVersion", 3), new XAttribute("refreshedVersion", 3), new XAttribute("minRefreshableVersion", 3),
                new XAttribute("recordCount", _records.Count),
                new XElement(PivotNs + "cacheSource", new XAttribute("type", "worksheet"),
                    new XElement(PivotNs + "worksheetSource", new XAttribute("ref", "A1:" + ColumnName(_headers.Length - 1) + DataSheet.RowCount.ToString(CultureInfo.InvariantCulture)), new XAttribute("sheet", "Data"))), fields));
        }

        private XDocument CacheRecords() => PivotDocument(new XElement(PivotNs + "pivotCacheRecords", new XAttribute("count", _records.Count),
            _records.Select(record => new XElement(PivotNs + "r", record.Select(item => new XElement(PivotNs + "x", new XAttribute("v", item)))))));

        private XDocument TableDefinition(int[] formats, int[] sourceFormats)
        {
            var root = new XElement(PivotNs + "pivotTableDefinition", new XAttribute("name", PivotName(_model.Name)),
                new XAttribute("cacheId", 1), new XAttribute("dataCaption", "Values"), new XAttribute("grandTotalCaption", "Grand Total"),
                new XAttribute("createdVersion", 3), new XAttribute("updatedVersion", 3), new XAttribute("minRefreshableVersion", 3),
                new XAttribute("compact", 0), new XAttribute("compactData", 0), new XAttribute("outline", 0), new XAttribute("outlineData", 0),
                new XAttribute("gridDropZones", 1), new XAttribute("showHeaders", 1), new XAttribute("showDrill", 1),
                new XAttribute("rowGrandTotals", _totalColumn ? 1 : 0), new XAttribute("colGrandTotals", _totalRow ? 1 : 0),
                new XElement(PivotNs + "location", new XAttribute("ref", "A1:" + ColumnName(_displayColumns - 1) + _displayRows.ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("firstHeaderRow", 0), new XAttribute("firstDataRow", _headerHeight), new XAttribute("firstDataCol", _rowWidth)));
            var fields = new XElement(PivotNs + "pivotFields", new XAttribute("count", _headers.Length));
            for (var column = 0; column < _headers.Length; column++)
            {
                var field = new XElement(PivotNs + "pivotField", new XAttribute("showAll", 0), new XAttribute("defaultSubtotal", 0));
                var axis = _model.RowFields.Contains(column) ? "axisRow" : _model.ColumnFields.Contains(column) ? "axisCol" : null;
                if (axis is not null)
                {
                    field.Add(new XAttribute("axis", axis), new XAttribute("compact", 0), new XAttribute("outline", 0));
                    if (sourceFormats[column] != 0) field.Add(new XAttribute("numFmtId", sourceFormats[column]));
                    if (_items[column].Count > 0)
                        field.Add(new XElement(PivotNs + "items", new XAttribute("count", _items[column].Count),
                            _items[column].Select((_, index) => new XElement(PivotNs + "item", new XAttribute("x", index)))));
                }
                if (_model.DataFields.Any(value => value.SourceColumn == column)) field.Add(new XAttribute("dataField", 1));
                fields.Add(field);
            }
            root.Add(fields);
            if (_model.RowFields.Count > 0)
                root.Add(new XElement(PivotNs + "rowFields", new XAttribute("count", _model.RowFields.Count),
                    _model.RowFields.Select(field => new XElement(PivotNs + "field", new XAttribute("x", field)))));
            root.Add(AxisItems("rowItems", _rowKeys, _model.RowFields.Count, _totalRow, false));
            var columnFields = _model.ColumnFields.Concat(_model.DataFields.Count > 1 ? new[] { -2 } : []).ToArray();
            if (columnFields.Length > 0)
                root.Add(new XElement(PivotNs + "colFields", new XAttribute("count", columnFields.Length),
                    columnFields.Select(field => new XElement(PivotNs + "field", new XAttribute("x", field)))));
            root.Add(AxisItems("colItems", _columnKeys, _model.ColumnFields.Count, _totalColumn, true));
            root.Add(new XElement(PivotNs + "dataFields", new XAttribute("count", _model.DataFields.Count), _model.DataFields.Select((field, index) =>
                new XElement(PivotNs + "dataField", new XAttribute("name", PivotString(_captions[index])), new XAttribute("fld", field.SourceColumn),
                    new XAttribute("subtotal", PivotAggregateName(field.Aggregate)), new XAttribute("numFmtId", formats[index]),
                    new XAttribute("showDataAs", field.ShowDataAs == XlsxPivotShowDataAs.PercentOfColumnTotal ? "percentOfCol" : "normal")))));
            root.Add(new XElement(PivotNs + "pivotTableStyleInfo", new XAttribute("name", "PivotStyleLight16"),
                new XAttribute("showRowHeaders", 1), new XAttribute("showColHeaders", 1), new XAttribute("showRowStripes", 0), new XAttribute("showColStripes", 0), new XAttribute("showLastColumn", 1)));
            return PivotDocument(root);
        }

        private XElement? AxisItems(string name, List<int[]> keys, int fields, bool total, bool columns)
        {
            // Each x maps by position to an axis field. With no records those fields have no items to point at,
            // so the axis has no item list (the element is optional).
            if (_records.Count == 0 && fields > 0) return null;
            var result = new XElement(PivotNs + name);
            foreach (var key in keys)
                for (var measure = 0; measure < (columns ? _model.DataFields.Count : 1); measure++)
                {
                    var item = new XElement(PivotNs + "i");
                    if (columns && _model.DataFields.Count > 1) item.Add(new XAttribute("i", measure));
                    foreach (var value in key) item.Add(new XElement(PivotNs + "x", new XAttribute("v", value)));
                    if (columns && _model.DataFields.Count > 1) item.Add(new XElement(PivotNs + "x", new XAttribute("v", measure)));
                    result.Add(item);
                }
            if (total)
                for (var measure = 0; measure < (columns ? _model.DataFields.Count : 1); measure++)
                {
                    var item = new XElement(PivotNs + "i", new XAttribute("t", "grand"));
                    if (columns && _model.DataFields.Count > 1) item.Add(new XAttribute("i", measure));
                    item.Add(new XElement(PivotNs + "x", new XAttribute("v", 0)));
                    result.Add(item);
                }
            result.Add(new XAttribute("count", result.Elements().Count()));
            return result;
        }
    }

    private sealed class PivotAccumulator
    {
        private int _count;
        private int _numbers;
        private double _sum;
        private double _mean;
        private double _squaredDistance;
        private double _minimum = double.PositiveInfinity;
        private double _maximum = double.NegativeInfinity;
        private double _product = 1;
        public void Add(PivotCacheValue value)
        {
            if (value.Kind == 'm') return;
            _count++;
            if (value.Kind is not ('n' or 'd')) return;
            var number = value.Number;
            _numbers++;
            _sum += number;
            var difference = number - _mean;
            _mean += difference / _numbers;
            _squaredDistance += difference * (number - _mean);
            _minimum = Math.Min(_minimum, number);
            _maximum = Math.Max(_maximum, number);
            _product *= number;
        }
        public double? Result(XlsxPivotAggregate aggregate) => aggregate switch
        {
            XlsxPivotAggregate.Count => _count,
            XlsxPivotAggregate.CountNumbers => _numbers,
            XlsxPivotAggregate.Sum => _sum,
            XlsxPivotAggregate.Average => _numbers == 0 ? null : _mean,
            XlsxPivotAggregate.Minimum => _numbers == 0 ? null : _minimum,
            XlsxPivotAggregate.Maximum => _numbers == 0 ? null : _maximum,
            XlsxPivotAggregate.Product => _numbers == 0 ? null : _product,
            XlsxPivotAggregate.StandardDeviation => _numbers < 2 ? null : Math.Sqrt(_squaredDistance / (_numbers - 1)),
            XlsxPivotAggregate.PopulationStandardDeviation => _numbers == 0 ? null : Math.Sqrt(_squaredDistance / _numbers),
            XlsxPivotAggregate.Variance => _numbers < 2 ? null : _squaredDistance / (_numbers - 1),
            XlsxPivotAggregate.PopulationVariance => _numbers == 0 ? null : _squaredDistance / _numbers,
            _ => throw new NotSupportedException("Unsupported PivotTable aggregation.")
        };
    }

    private readonly record struct PivotCacheValue(char Kind, string Text)
    {
        public double Number => Kind == 'd' ? DateTime.Parse(Text, CultureInfo.InvariantCulture).ToOADate()
            : double.Parse(Text, CultureInfo.InvariantCulture);
        public object? DisplayValue => Kind switch { 'm' => "(blank)", 'n' => Number,
            'd' => DateTime.Parse(Text, CultureInfo.InvariantCulture), 'b' => Text == "1", _ => Text };
        public XElement Xml() => Kind == 'm' ? new(PivotNs + "m") : new(PivotNs + Kind.ToString(), new XAttribute("v", Kind == 's' ? PivotString(Text) : Text));
        public static PivotCacheValue From(object? value)
        {
            if (value is null or DBNull) return new('m', "");
            if (value is DateTimeOffset offset) value = offset.DateTime;
            if (value is DateOnly date) value = date.ToDateTime(TimeOnly.MinValue);
            if (value is DateTime time)
                // Excel has no date before 1900: the zero date (DateTime.MinValue) and older dates are blank.
                return time.Year < 1900 ? new('m', "") : new('d', WholeSecond(time).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
            if (value is bool boolean) return new('b', boolean ? "1" : "0");
            if (value is TimeOnly timeOnly) value = timeOnly.ToTimeSpan().TotalDays;
            if (value is TimeSpan timeSpan) value = timeSpan.TotalDays;
            if (value is byte or sbyte or short or ushort or int or uint or long or ulong or decimal or double or float)
            {
                var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (number == 0) number = 0d; // -0 and 0 are one item
                if (double.IsFinite(number)) return new('n', number.ToString("R", CultureInfo.InvariantCulture));
            }
            return new('s', Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
        }

        // Excel's pivot cache holds dates to the nearest second.
        private static DateTime WholeSecond(DateTime time)
        {
            var ticks = time.Ticks + TimeSpan.TicksPerSecond / 2;
            ticks -= ticks % TimeSpan.TicksPerSecond;
            return new(ticks > DateTime.MaxValue.Ticks ? ticks - TimeSpan.TicksPerSecond : ticks);
        }
    }

    private sealed class PivotCacheValueComparer : IEqualityComparer<PivotCacheValue>
    {
        public static readonly PivotCacheValueComparer Instance = new();
        public bool Equals(PivotCacheValue left, PivotCacheValue right) => left.Kind == right.Kind
            && (left.Kind == 's' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Equals(left.Text, right.Text);
        public int GetHashCode(PivotCacheValue value) => HashCode.Combine(value.Kind,
            (value.Kind == 's' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).GetHashCode(value.Text));
    }

    private sealed class PivotAxisComparer : IComparer<int[]>
    {
        public static readonly PivotAxisComparer Instance = new();
        public int Compare(int[]? left, int[]? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
            {
                var result = left[index].CompareTo(right[index]);
                if (result != 0) return result;
            }
            return left.Length.CompareTo(right.Length);
        }
    }

    private static int AddAxisKey(List<int[]> keys, Dictionary<string, int> indices, int[] key)
    {
        var serialized = string.Join(",", key);
        if (indices.TryGetValue(serialized, out var found)) return found;
        indices.Add(serialized, keys.Count);
        keys.Add(key);
        return keys.Count - 1;
    }

    private static string[] UniquePivotNames(IEnumerable<string> names, IEnumerable<string>? reserved = null)
    {
        var used = new HashSet<string>(reserved ?? [], StringComparer.OrdinalIgnoreCase);
        return names.Select((source, index) =>
        {
            var stem = string.IsNullOrWhiteSpace(source) ? "Column " + (index + 1).ToString(CultureInfo.InvariantCulture) : source.Trim();
            if (stem.Length > 255) stem = stem[..255];
            var name = stem;
            for (var suffix = 2; !used.Add(name); suffix++)
            {
                var ending = " (" + suffix.ToString(CultureInfo.InvariantCulture) + ")";
                name = stem[..Math.Min(stem.Length, 255 - ending.Length)] + ending;
            }
            return name;
        }).ToArray();
    }

    private static string PivotName(string source)
    {
        var name = new string((source ?? "").Where(character => char.IsLetterOrDigit(character) || character == '_').Take(200).ToArray());
        return name.Length == 0 ? "PivotTable1" : "Pivot_" + name;
    }

    private static string PivotAggregateName(XlsxPivotAggregate aggregate) => aggregate switch
    {
        XlsxPivotAggregate.Sum => "sum", XlsxPivotAggregate.Count => "count", XlsxPivotAggregate.Average => "average",
        XlsxPivotAggregate.Minimum => "min", XlsxPivotAggregate.Maximum => "max", XlsxPivotAggregate.Product => "product",
        XlsxPivotAggregate.CountNumbers => "countNums", XlsxPivotAggregate.StandardDeviation => "stdDev",
        XlsxPivotAggregate.PopulationStandardDeviation => "stdDevp", XlsxPivotAggregate.Variance => "var",
        XlsxPivotAggregate.PopulationVariance => "varp", _ => throw new NotSupportedException("Unsupported PivotTable aggregation.")
    };

    private static string PivotAggregateCaption(XlsxPivotAggregate aggregate) => aggregate switch
    {
        XlsxPivotAggregate.CountNumbers => "Count Numbers", XlsxPivotAggregate.StandardDeviation => "StdDev",
        XlsxPivotAggregate.PopulationStandardDeviation => "StdDevP", XlsxPivotAggregate.PopulationVariance => "VarP",
        _ => char.ToUpperInvariant(PivotAggregateName(aggregate)[0]) + PivotAggregateName(aggregate)[1..]
    };

    // Encode SpreadsheetML ST_Xstring before XAttribute performs ordinary XML escaping.
    // Literal escape-looking text and controls must decode identically in Data and cache.
    private static string PivotString(string value)
    {
        var encoded = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '_' && index + 6 < value.Length && value[index + 1] == 'x' && value[index + 6] == '_'
                && value.AsSpan(index + 2, 4).IndexOfAnyExcept("0123456789ABCDEFabcdef") < 0)
                encoded.Append("_x005F_");
            else if (char.IsHighSurrogate(character) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
            {
                encoded.Append(character).Append(value[++index]);
            }
            else if (character == '\r' || !XmlConvert.IsXmlChar(character))
                encoded.Append("_x").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture)).Append('_');
            else encoded.Append(character);
        }
        return encoded.ToString();
    }

    private static int EnsurePivotFormat(XDocument styles, string? format)
    {
        if (string.IsNullOrEmpty(format)) return 0;
        var formats = styles.Root!.Element(PivotNs + "numFmts");
        if (formats is null) { formats = new XElement(PivotNs + "numFmts"); styles.Root.AddFirst(formats); }
        var found = formats.Elements().FirstOrDefault(element => (string?)element.Attribute("formatCode") == format);
        if (found is not null) return (int)found.Attribute("numFmtId")!;
        var id = Math.Max(164, formats.Elements().Select(element => (int?)element.Attribute("numFmtId") ?? 0).DefaultIfEmpty(163).Max() + 1);
        formats.Add(new XElement(PivotNs + "numFmt", new XAttribute("numFmtId", id), new XAttribute("formatCode", format)));
        formats.SetAttributeValue("count", formats.Elements().Count());
        return id;
    }

    private static XDocument PivotDocument(XElement root) => new(new XDeclaration("1.0", "utf-8", "yes"), root);
    private static XDocument ReadPivotPart(ZipArchive zip, string path)
    {
        using var stream = (zip.GetEntry(path) ?? throw new InvalidDataException("Missing workbook part: " + path)).Open();
        return XDocument.Load(stream);
    }
    private static void ReplacePivotPart(ZipArchive zip, string path, XDocument document)
    {
        zip.GetEntry(path)?.Delete();
        using var stream = zip.CreateEntry(path, CompressionLevel.Optimal).Open();
        document.Save(stream, SaveOptions.DisableFormatting);
    }
    private static void AddRelationship(ZipArchive zip, string path, string id, string type, string target)
    {
        var document = zip.GetEntry(path) is null ? PivotDocument(new XElement(PackageRelNs + "Relationships")) : ReadPivotPart(zip, path);
        document.Root!.Add(new XElement(PackageRelNs + "Relationship", new XAttribute("Id", id),
            new XAttribute("Type", PivotRelBase + type), new XAttribute("Target", target)));
        ReplacePivotPart(zip, path, document);
    }
}
