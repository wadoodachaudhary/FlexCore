using System.Data;
using System.Globalization;

namespace Fx.ControlKit.Reports;

public sealed partial class ReportLayoutSession
{
    private sealed class RuntimeState
    {
        public DateTime PrintTime { get; init; } = DateTime.Now;
        public Dictionary<string, object?> Shared { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(ReportDefinition Definition, Dictionary<string, object> Parameters, List<(string Alias, object? Value)> Filters, DataTable Data, DataTable Filtered)> Queries { get; } = [];
        /// <summary>Accepts a subreport query failure in place of the subreport's records; null accepts none and the run fails.</summary>
        public Func<Exception, bool>? TolerateSubreportQueryError { get; init; }
        /// <summary>Subreport queries that failed with an accepted error, keyed as <see cref="Queries"/>, so none is sent twice.
        /// A drill view shares its run's list.</summary>
        public List<(ReportDefinition Definition, Dictionary<string, object> Parameters, List<(string Alias, object? Value)> Filters, string Message)> FailedQueries { get; init; } = [];
        /// <summary>The subreport objects of this run that printed an error in place of their records.</summary>
        public List<ReportSubreportError> SubreportErrors { get; } = [];
        public int Instances { get; set; }
        public int QueryRows { get; set; }
        public bool HasPageConditions { get; set; }
        public bool HasGrowingText { get; set; }
        /// <summary>The run's deferred page tokens by their text. Order is the token's place in the replacement order: the
        /// tokens that resolve to markup built from the page's value first, then those that resolve to encoded text, each
        /// kind in the order it was registered.</summary>
        public Dictionary<string, (long Order, bool Markup, Func<int, int, bool, string> Value)> PageTokens { get; } = new(StringComparer.Ordinal);
        public bool PhysicalSchedule { get; set; }
        /// <summary>The variables of the run's reports, worked out at the run's first page break that needs them.</summary>
        public RunVariables? Variables { get; set; }
        public List<ReportLayoutSession> Sessions { get; } = [];
        public Dictionary<PrintItemKey, Item> PrintedItems { get; set; } = new();
        public Dictionary<PrintBandKey, bool> PrintedVisibility { get; set; } = new();
        public Dictionary<PrintBandKey, PrintSectionFormat> PrintedSections { get; set; } = new();
        public List<HashSet<PrintBandKey>> BlankHistory { get; } = [];
        /// <summary>The states the page replays of one pagination left, to tell a cycle from a layout still settling.</summary>
        public HashSet<(long, long, int)> ReplayStates { get; } = [];
        public Dictionary<(ReportLayoutSession Owner, string Section, int Occurrence), bool> PrintedBlank { get; set; } = new();
    }
    private readonly RuntimeState _state;
    private readonly int _depth;
    private readonly Func<ReportDefinition, IReadOnlyDictionary<string, object>, DataTable>? _executeSubreport;
    private readonly Dictionary<string, object?> _globals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Name, int Row), object?> _bandFormulaCache = new();
    private readonly HashSet<(string Name, int Row)> _evaluating = new();
    private readonly Dictionary<(string Name, bool Page), bool> _dependencies = new();
    private object? _formulaPage;
    private object? _formulaPages;
    private bool _repeatedHeader;
    private readonly Dictionary<(string Id, int Row), (bool Area, bool Section, bool AreaHidden, bool SectionHidden)> _suppression = new();
    private readonly Dictionary<(string Element, int Row), VariableSnapshot> _onDemandVariables = new();

    private void CaptureOnDemandVariables(Band band)
    {
        VariableSnapshot? snapshot = null;
        foreach (var item in band.Items)
            if (_layout.OnDemandSubreports.ContainsKey(item.Element.Id))
                _onDemandVariables[(item.Element.Id, item.Row)] = snapshot ??= CaptureVariables();
    }

    private Func<string, CrystalValueType?>? _referenceTypeDelegate;
    private Func<string, int>? _groupingLevelDelegate;
    private Func<string, object?>? _documentPropertyDelegate;
    private CrystalFormulaContext Context(int row, object? page = null, object? count = null, string? currentField = null) => new()
    {
        Resolve = reference => Value(reference, row), ReferenceType = _referenceTypeDelegate ??= ReferenceType,
        Aggregate = (op, field, group) => IsParameter(field)
            ? throw new NotSupportedException($"{op} ({field}): a parameter is summarized as an array or range value, not through the record summary context.")
            : Summary(new(SummaryOperation(op), field, group), row),
        WeightedAverage = (field, weight, group) => Summary(new("Weighted Average", field, group) { WeightField = weight }, row),
        ConditionalAggregate = (op, field, group, condition) => Summary(new(SummaryOperation(op), field, group) { GroupLevel = ConditionLevel(group, condition) }, row),
        GroupName = (field, condition) => GroupNameValue(condition is null ? GroupLevel(field) : ConditionLevel(field, condition), row),
        Relative = (field, offset) => row + offset >= 0 && row + offset < _rows.Length ? Value(field, row + offset) : null,
        CurrentFieldValue = () => string.IsNullOrEmpty(currentField) ? null : Value(currentField, row),
        SharedVariables = _state.Shared, GlobalVariables = _globals, Now = _printTime,
        RecordIndex = row, RecordCount = _rows.Length, PageNumber = page ?? _formulaPage ?? 1, TotalPageCount = count ?? _formulaPages ?? 1,
        InRepeatedGroupHeader = _repeatedHeader, GroupNumber = () => GroupNumber(row),
        DrillDownGroupLevel = _drillDownGroupLevel,
        GroupingLevel = _groupingLevelDelegate ??= field => _layout.Document.Groups.FindIndex(g => g.Condition.Trim().Equals(field.Trim(), StringComparison.OrdinalIgnoreCase)) + 1,
        HierarchicalChildren = level => HierarchicalChildren(level, row),
        DocumentProperty = _documentPropertyDelegate ??= name => name switch
        {
            "reporttitle" => ReportTitle, "reportcomments" => _layout.Document.Comments, "fileauthor" => _layout.Document.Author,
            "filename" => FilePathAndName, "filecreationdate" => FileCreationTime.Date,
            "modificationdate" => ModificationTime.Date, "modificationtime" => ModificationTime.TimeOfDay,
            _ => throw new NotSupportedException($"Document property '{name}' is not available to this report run.")
        }
    };

    // Crystal's file properties: the report's own path, else the document's, and the time stamps saved with it. Crystal prints the
    // property set's creation stamp (rewritten by its designer on every save) as the modification date; a document saved without
    // stamps reads its file's, and one that has no file prints the print time.
    private string FilePathAndName => _layout.Document.ReportFilePath is { Length: > 0 } path ? path
        : _layout.Document.SourcePath is { Length: > 0 } source ? source : _layout.Document.SourceName;
    private DateTime FileCreationTime => (_layout.Document.Created ?? _layout.Document.LastSaved)?.ToLocalTime() ?? SourceFileTime(File.GetCreationTime) ?? _printTime;
    private DateTime ModificationTime => (_layout.Document.Created ?? _layout.Document.LastSaved)?.ToLocalTime() ?? SourceFileTime(File.GetLastWriteTime) ?? _printTime;
    private DateTime? SourceFileTime(Func<string, DateTime> read)
        => _layout.Document.SourcePath is { Length: > 0 } path && File.Exists(path) ? read(path) : null;

    // Crystal's ReportTitle is the saved summary title, blank when none was saved; the document title falls back to other text for display.
    private string ReportTitle => _layout.Document.SourceDocument?.Root is not { } root ? _layout.Document.Title
        : string.IsNullOrWhiteSpace((string?)root.Element("Summaryinfo")?.Attribute("ReportTitle")) ? "" : _layout.Document.Title;

    // Crystal types every reference statically: fields and formulas by their value type, parameters by their prompt kind (a multi-value
    // parameter reads as an array, a range-capable one as a range) and summaries by their operation.
    private Dictionary<string, CrystalValueType?>? _referenceTypes;
    private CrystalValueType? ReferenceType(string reference)
    {
        if (_referenceTypes is null)
        {
            var types = new Dictionary<string, CrystalValueType?>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in _layout.Document.Fields) types.TryAdd(field.Reference, CrystalValueType.FromXml(field.Type));
            foreach (var parameter in _layout.Document.Parameters)
                types["{?" + parameter.Name + "}"] = CrystalValueType.FromXml(parameter.Type, parameter.AllowMultiple, parameter.AllowRange);
            foreach (var (name, summary) in _layout.Summaries.Concat(_layout.RunningTotals))
                types.TryAdd(name, summary.Operation.ToLowerInvariant() is "count" or "distinctcount" or "sum" or "average" or "avg" ? new(CrystalBaseType.Number)
                    : summary.Operation.ToLowerInvariant() is "minimum" or "maximum" && types.GetValueOrDefault(summary.Field) is { } fieldType ? fieldType with { IsArray = false, IsRange = false } : null);
            foreach (var name in _layout.GroupNames.Keys) types.TryAdd(name, new(CrystalBaseType.String));
            _referenceTypes = types;
        }
        return _referenceTypes.GetValueOrDefault(reference.Trim());
    }

    private static string SummaryOperation(string op) => op.ToLowerInvariant() switch
    {
        "avg" or "average" => "Average", "distinctcount" => "DistinctCount", "minimum" => "Minimum", "maximum" => "Maximum", "count" => "Count", "sum" => "Sum",
        _ => throw new NotSupportedException($"Summary operation '{op}' is not implemented.")
    };

    // Sum ({field}, {group field}, "monthly"): the group on that field whose condition has that name.
    private int ConditionLevel(string group, string condition)
    {
        for (var level = 0; level < _layout.Document.Groups.Count; level++)
            if (_layout.Document.Groups[level].Condition.Trim().Equals(group.Trim(), StringComparison.OrdinalIgnoreCase)
                && ConditionNamed(Options(level)?.ConditionKind ?? 0, condition, ReferenceType(group)?.BaseType)) return level;
        throw new InvalidDataException($"There must be a group on {group} with the condition \"{condition}\" for this summary.");
    }

    // Crystal numbers group instances in print order; the number advances whenever any group changes (DataContext).
    private (DataRow[]? Rows, int[] Numbers) _groupNumbers = (null, []);
    private int GroupNumber(int row)
    {
        if (!ReferenceEquals(_groupNumbers.Rows, _rows))
        {
            var numbers = new int[_rows.Length];
            var innermost = _layout.Document.Groups.Count - 1;
            for (var index = 0; index < numbers.Length; index++)
                numbers[index] = index == 0 ? 1 : numbers[index - 1] + (innermost >= 0 && !SameGroup(index - 1, index, innermost) ? 1 : 0);
            _groupNumbers = (_rows, numbers);
        }
        return row < 0 || _rows.Length == 0 ? 1 : _groupNumbers.Numbers[Math.Min(row, _rows.Length - 1)];
    }

    private bool DependsOn(string reference, bool page, HashSet<string>? stack = null)
    {
        var key = (reference, page);
        if (_dependencies.TryGetValue(key, out var cached)) return cached;
        if (!_layout.Formulas.TryGetValue(reference, out var formula)) return page && SpecialName(reference) is "pagenumber" or "totalpagecount" or "pagenofm";
        stack ??= new(StringComparer.OrdinalIgnoreCase);
        if (!stack.Add(reference)) throw new InvalidDataException($"Circular formula reference '{reference}'.");
        var result = (page ? formula.UsesPageContext : formula.UsesPersistentVariables) || formula.References.Any(r => DependsOn(r, page, stack));
        stack.Remove(reference);
        return _dependencies[key] = result;
    }

    private object? FormulaValue(string reference, int row) => ScheduledValue(reference, row);

    private void PrepareRows()
    {
        if (_layout.RecordSelection is { } selection)
        {
            RequireReadTime(selection, "Record selection");
            _rows = _rows.Where((_, index) => CrystalFormula.Boolean(selection.EvaluateRecordSelection(Context(index)))).ToArray();
            ClearValues();
        }
        if (_linkSelections.Count > 0)
        {
            foreach (var link in _linkSelections) RequireReadTime(_layout.Formulas[link.Field], "Subreport link selection");
            var matches = _linkSelections.Select(link => (link.Field, Match: LinkMatcher(link.Value))).ToArray();
            _rows = _rows.Where((_, index) => matches.All(link => link.Match(Value(link.Field, index)))).ToArray();
            ClearValues();
        }
        var recordSorts = _layout.Document.Sorts.Where(s => s.SortType == "RecordSortField").ToArray();
        foreach (var reference in _layout.Document.Groups.Select(g => g.Condition).Concat(recordSorts.Select(s => s.Field.Reference)))
            if (_layout.Formulas.TryGetValue(reference, out var formula)) RequireReadTime(formula, "Sort/group");
        foreach (var named in _layout.GroupOptions.Values.SelectMany(o => o.SpecifiedGroups)) RequireReadTime(named.Selection, "Specified group");
        DiscardUnspecified();
        var sort = Enumerable.Range(0, _layout.Document.Groups.Count)
            .SelectMany(level => GroupSortKeys(level).Select(key => (Key: key, Descending: _layout.Document.Groups[level].SortDirection.StartsWith("Descending", StringComparison.OrdinalIgnoreCase))))
            .Concat(recordSorts.Select(s => (Key: (Func<int, object?>)(row => Value(s.Field.Reference, row)), Descending: s.Direction.StartsWith("Descending", StringComparison.OrdinalIgnoreCase)))).ToArray();
        var keys = _rows.Select((data, index) => (Data: data, Index: index, Keys: sort.Select(s => s.Key(index)).ToArray())).ToArray();
        Array.Sort(keys, (left, right) =>
        {
            for (var i = 0; i < sort.Length; i++) { var order = CompareSortValues(left.Keys[i], right.Keys[i]); if (order != 0) return sort[i].Descending ? -order : order; }
            return left.Index.CompareTo(right.Index);
        });
        _rows = keys.Select(k => k.Data).ToArray(); ClearValues();
        OrderHierarchies();
        var discarded = ApplyGroupSorts();
        // Grand and group totals still count the groups a Top/Bottom N sort discards, as group selection's do.
        _summaryRows = _rows;
        if (discarded.Count > 0) { _rows = _rows.Where(data => !discarded.Contains(data)).ToArray(); ClearValues(); }
        if (_layout.GroupSelection is { } groupSelection)
        {
            if (groupSelection.RequiresPrintPass || groupSelection.UsesPersistentVariables || groupSelection.UsesPageContext || groupSelection.References.Any(r => r.StartsWith("{#", StringComparison.Ordinal) || NeedsPrintState(r) || DependsOn(r, true)))
                throw new NotSupportedException("Group selection cannot use print-time state.");
            _rows = _rows.Where((_, index) => CrystalFormula.Boolean(groupSelection.Evaluate(Context(index)))).ToArray();
            ClearValues();
        }
    }
    private void RequireReadTime(CrystalFormula formula, string name)
    {
        if (formula.RequiresPrintPass || RequiredTime(formula) == CrystalEvaluationTime.WhilePrintingRecords)
            throw new NotSupportedException(name + " cannot depend on print-time formulas.");
    }
    // A formula whose only print-time need is a group or report summary of read-time values (no variable, page or record
    // context) is known for every record once they are read: Crystal groups a cross-tab by such a formula.
    private bool SummaryBound(CrystalFormula formula, HashSet<string>? visiting = null)
    {
        if (formula.RequiresPrintPass || formula.UsesPageContext || formula.UsesSharedVariables || formula.UsesRecordContext
            || formula.UsesPersistentVariables || formula.UsesGroupNumber || formula.EvaluationTime is CrystalEvaluationTime.WhilePrintingRecords) return false;
        visiting ??= new(StringComparer.OrdinalIgnoreCase);
        foreach (var dependency in formula.References)
        {
            if (!visiting.Add(dependency)) continue;
            if (_layout.Formulas.TryGetValue(dependency, out var nested)) { if (!SummaryBound(nested, visiting)) return false; }
            else if (EvaluationTime(dependency) == CrystalEvaluationTime.WhilePrintingRecords) return false;
        }
        return true;
    }
    private void ClearValues() { _bandFormulaCache.Clear(); _groupRanges.Clear(); _groupStarts.Clear(); _summaryCache.Clear(); _runningValues.Clear(); }

    private string DeferredPageValue(string reference, int row, string format, ReportNativeDateTimeFormat? nativeDateTime, ReportNativeNumberFormat? nativeNumber, ReportNativeNumericFormat? nativeNumeric)
    {
        if (NeedsPrintState(reference)) throw new NotSupportedException("Page formulas cannot mutate shared/global variables during pagination.");
        var token = Guid.NewGuid().ToString("N") + PageTokenSuffix;
        _state.PageTokens[token] = (PageTextOrder + _state.PageTokens.Count, false, (page, count, repeated) =>
        {
            var previousPage = _formulaPage; var previousCount = _formulaPages; var previousRepeat = _repeatedHeader;
            try { _formulaPage = page; _formulaPages = count; _repeatedHeader = repeated; return Format(reference, row, format, nativeDateTime, nativeNumber, nativeNumeric); }
            finally { _formulaPage = previousPage; _formulaPages = previousCount; _repeatedHeader = previousRepeat; }
        });
        return token;
    }
    // A page value whose markup depends on the value itself (a chart marker is placed by its text width): the token
    // stands for the whole markup and resolves to the markup built from that page's value.
    private string DeferredPageMarkup(string reference, int row, Func<string, string> markup)
    {
        var token = DeferredPageValue(reference, row, "", null, null, null);
        var (order, _, value) = _state.PageTokens[token];
        _state.PageTokens[token] = (order - PageTextOrder, true, (page, count, repeated) => markup(value(page, count, repeated)));
        return token;
    }
    // Table fragments carry plain cell text, independently of the band's HTML. Resolve a caption
    // at its final logical page (including resets and repeated headers), never on the cached grid.
    private ReportTableFragment? ResolveTablePageValues(ReportTableFragment? table, int page, int count, bool repeated)
    {
        if (table is null || _state.PageTokens.Count == 0) return table;
        string Value(string text) => text.Contains(PageTokenSuffix, StringComparison.Ordinal)
            ? ResolvePageText(text, page, count, repeated, plainText: true) : text;
        return table with
        {
            Cells = table.Cells.Select(Value).ToArray(),
            Columns = table.Columns.Select(c => c with { Caption = Value(c.Caption) }).ToArray(),
            LayoutCells = table.LayoutCells?.Select(c => c with { Text = Value(c.Text),
                Nested = ResolveTablePageValues(c.Nested, page, count, repeated) }).ToArray()
        };
    }

    // A deferred token is 32 hexadecimal digits and this suffix; no token contains or overlaps another.
    private const string PageTokenSuffix = "-formula";
    private const int PageTokenDigits = 32;
    private const long PageTextOrder = 1L << 32;
    // A run registers a token for every record of each page-dependent value, so the tokens of a text are found by their
    // shape and looked up, never by trying every registered token. They are replaced in the replacement order, and the
    // text a token resolves to is searched only for tokens later in that order, as replacing every registered token in
    // turn would leave it.
    private string ResolvePageValues(string html, int page, int count, bool repeated = false)
        => ResolvePageText(html, page, count, repeated, plainText: false);

    private string ResolvePageText(string html, int page, int count, bool repeated, bool plainText)
    {
        if (_state.PageTokens.Count == 0) return html;
        SortedDictionary<long, string>? pending = null;
        FindPageTokens(html, long.MinValue, ref pending);
        while (pending is { Count: > 0 })
        {
            var token = pending.First();
            pending.Remove(token.Key);
            var entry = _state.PageTokens[token.Value];
            var value = entry.Value(page, count, repeated);
            if (!entry.Markup && !plainText) value = ReportObjectRenderer.Encode(value);
            html = html.Replace(token.Value, value, StringComparison.Ordinal);
            FindPageTokens(value, token.Key, ref pending);
        }
        return html;
    }
    private void FindPageTokens(string text, long after, ref SortedDictionary<long, string>? found)
    {
        var at = text.IndexOf(PageTokenSuffix, StringComparison.Ordinal);
        if (at < 0) return;
        var tokens = _state.PageTokens.GetAlternateLookup<ReadOnlySpan<char>>();
        for (; at >= 0; at = text.IndexOf(PageTokenSuffix, at + PageTokenSuffix.Length, StringComparison.Ordinal))
            if (at >= PageTokenDigits && tokens.TryGetValue(text.AsSpan(at - PageTokenDigits, PageTokenDigits + PageTokenSuffix.Length), out var token, out var entry) && entry.Order > after)
                (found ??= new())[entry.Order] = token;
    }

    private bool UsesPage(CrystalFormula formula) => formula.UsesPageContext || formula.References.Any(r => DependsOn(r, true));
    private bool? _pageCountShapesBody;
    /// <summary>False when the total page count can reach nothing but the text of page-footer objects: no formula or
    /// conditional format reads it (directly, through the special field, or through a custom function, whose body is not
    /// looked at), and the TotalPageCount and PageNofM fields are placed only in page footers. The page count then decides
    /// neither where a body section, page header or repeated group header prints nor what it prints.</summary>
    private bool PageCountShapesBody => _pageCountShapesBody ??= PageCountReachesBody();
    private bool PageCountReachesBody()
    {
        static bool IsCount(string reference) => SpecialName(reference) is "totalpagecount" or "pagenofm";
        static bool Reads(CrystalFormula formula) => formula.UsesTotalPageCount || formula.CustomFunctions.Count > 0 || formula.References.Any(IsCount);
        return _layout.Formulas.Values.Concat(_layout.SectionConditions.Values.SelectMany(c => c.Values))
                .Concat(_layout.AreaConditions.Values.SelectMany(c => c.Values))
                .Concat(_layout.ObjectConditions.Values.SelectMany(c => c.Values)).Any(Reads)
            || _layout.Document.Sections.Where(section => section.Kind != "PageFooter").SelectMany(section => section.Elements)
                .Any(e => IsCount(e.Binding) || e.Visual.Runs.Any(r => IsCount(r.Binding)));
    }
    private static readonly KeyValuePair<string, CrystalFormula>[] NoConditions = [];
    // The layout's conditional formulas do not change while the session lives; each (table, id, page dependence) list is built once.
    private readonly Dictionary<(Dictionary<string, Dictionary<string, CrystalFormula>> Table, string Id, bool PageOnly), KeyValuePair<string, CrystalFormula>[]> _conditionLists = new();
    private KeyValuePair<string, CrystalFormula>[] ConditionList(Dictionary<string, Dictionary<string, CrystalFormula>> table, string id, bool pageOnly)
    {
        if (!table.TryGetValue(id, out var conditions) || conditions.Count == 0) return NoConditions;
        var key = (table, id, pageOnly);
        if (!_conditionLists.TryGetValue(key, out var list))
            _conditionLists[key] = list = conditions.Where(c => UsesPage(c.Value) == pageOnly).ToArray();
        return list;
    }
    private IEnumerable<KeyValuePair<string, CrystalFormula>> Conditions(Dictionary<string, Dictionary<string, CrystalFormula>> table, string id, bool pageOnly) =>
        ConditionList(table, id, pageOnly);
    private bool PageSuppresses(Dictionary<string, Dictionary<string, CrystalFormula>> table, string id)
    {
        foreach (var condition in ConditionList(table, id, true))
            if (condition.Key.Equals("EnableSuppress", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
    private object? ConditionValue(CrystalFormula formula, int row, bool pageOnly, string? currentField = null)
    {
        if (formula.EvaluationTime is { } requested && requested < RequiredTime(formula))
            throw new InvalidDataException($"Conditional formula {requested} cannot depend on later-pass values.");
        if (formula.UsesPersistentVariables && formula.EvaluationTime is CrystalEvaluationTime.BeforeReadingRecords or CrystalEvaluationTime.WhileReadingRecords)
            throw new NotSupportedException("Early-pass variable assignments in inline formatting formulas are not scheduled. Use a named formula field dependency.");
        if (_preparingFurniture && !_replayingPrint && formula.WritesPersistentVariables)
            throw new NotSupportedException("Page header/footer formatting cannot assign persistent variables during speculative measurement.");
        if (pageOnly && !_replayingPrint && NeedsPrintState(formula))
            throw new NotSupportedException("Page-dependent formatting cannot mutate shared/global variables.");
        var value = formula.Evaluate(Context(row, currentField: currentField), out var stopped);
        // A condition that stopped at a null value may have set some of the variables it assigns and not the rest (Furnish).
        if (stopped && formula.WritesPersistentVariables) _state.Sessions[0]._assignmentFailures++;
        return value;
    }
    private static ReportDesignerSection CopySection(ReportDesignerSection source) => new()
        {
            Id = source.Id, Name = source.Name, SourceKey = source.SourceKey, Kind = source.Kind, AreaId = source.AreaId, AreaName = source.AreaName, GroupId = source.GroupId,
            HeightTwips = source.HeightTwips, IsSuppressed = source.IsSuppressed, HideForDrillDown = source.HideForDrillDown,
            PrintAtBottomOfPage = source.PrintAtBottomOfPage, SuppressIfBlank = source.SuppressIfBlank, UnderlayFollowingSections = source.UnderlayFollowingSections,
            RelativePositions = source.RelativePositions, NewPageBefore = source.NewPageBefore, NewPageAfter = source.NewPageAfter,
            ResetPageNumberAfter = source.ResetPageNumberAfter, RuntimeArea = source.RuntimeArea,
            KeepTogether = source.KeepTogether, BackgroundColor = source.BackgroundColor, Elements = source.Elements
        };
    // `only` evaluates that one conditional property and leaves the suppression state alone; `skip` leaves one property as the source has it.
    // `allowShared` lets a page-only evaluation hand back the source itself when the copy would equal it field for field
    // (no page-dependent conditions, and the stored suppression states already applied); the caller must not mutate it.
    private ReportDesignerSection ApplySectionConditions(ReportDesignerSection source, int row, bool pageOnly = false, bool? endingOnly = null, string? only = null, string? skip = null,
        bool allowShared = false)
    {
        if (allowShared && pageOnly && endingOnly is null && only is null && skip is null
            && ConditionList(_layout.AreaConditions, source.Id, true).Length == 0 && ConditionList(_layout.SectionConditions, source.Id, true).Length == 0)
        {
            var stored = _suppression.GetValueOrDefault((source.Id, row));
            if (source.IsSuppressed == (stored.Area || stored.Section) && source.HideForDrillDown == (stored.AreaHidden || stored.SectionHidden)) return source;
        }
        var section = CopySection(source);
        section.RuntimeArea ??= _layout.Areas.GetValueOrDefault(source.Id);
        var states = pageOnly ? _suppression.GetValueOrDefault((source.Id, row)) :
            (Area: !PageSuppresses(_layout.AreaConditions, source.Id) && !MutableCondition(_layout.AreaConditions, source.Id, "EnableSuppress") && _layout.Areas.GetValueOrDefault(source.Id)?.Suppressed == true,
                Section: !PageSuppresses(_layout.SectionConditions, source.Id) && !MutableCondition(_layout.SectionConditions, source.Id, "EnableSuppress") && source.IsSuppressed,
                AreaHidden: !MutableCondition(_layout.AreaConditions, source.Id, "EnableHideForDrillDown") && _layout.Areas.GetValueOrDefault(source.Id)?.Hidden == true,
                SectionHidden: !MutableCondition(_layout.SectionConditions, source.Id, "EnableHideForDrillDown") && source.HideForDrillDown);
        foreach (var entry in Conditions(_layout.AreaConditions, source.Id, pageOnly).Select(c => (Condition: c, Area: true))
                     .Concat(Conditions(_layout.SectionConditions, source.Id, pageOnly).Select(c => (Condition: c, Area: false))))
        {
            var condition = entry.Condition;
            if (endingOnly is { } ending && EndingProperty(condition.Key) != ending) continue;
            if (only is not null && !condition.Key.Equals(only, StringComparison.OrdinalIgnoreCase)
                || skip is not null && condition.Key.Equals(skip, StringComparison.OrdinalIgnoreCase)) continue;
            // Until the first physical replay records page formats, page-only conditions use the tentative page number.
            if (_physicalPageSchedule && !_replayingPrint && (NeedsPrintState(condition.Value)
                || UsesPage(condition.Value) && (_state.PrintedVisibility.Count > 0 || _state.PrintedSections.Count > 0))) continue;
            var value = ConditionValue(condition.Value, row, pageOnly);
            switch (condition.Key.ToLowerInvariant())
            {
                case "enablesuppress": if (entry.Area) states.Area = CrystalFormula.Boolean(value); else states.Section = CrystalFormula.Boolean(value); break;
                case "enablehidefordrilldown": if (entry.Area) states.AreaHidden = CrystalFormula.Boolean(value); else states.SectionHidden = CrystalFormula.Boolean(value); break;
                case "enablenewpagebefore":
                    if (entry.Area && section.RuntimeArea is { } beforeArea) section.RuntimeArea = beforeArea with { NewPageBefore = CrystalFormula.Boolean(value) };
                    else section.NewPageBefore = CrystalFormula.Boolean(value);
                    break;
                case "enablenewpageafter":
                    if (entry.Area && section.RuntimeArea is { } afterArea) section.RuntimeArea = afterArea with { NewPageAfter = CrystalFormula.Boolean(value) };
                    else section.NewPageAfter = CrystalFormula.Boolean(value);
                    break;
                case "enableresetpagenumberafter": section.ResetPageNumberAfter = CrystalFormula.Boolean(value); break;
                case "enablekeeptogether": section.KeepTogether = CrystalFormula.Boolean(value); break;
                case "enablesuppressifblank": section.SuppressIfBlank = CrystalFormula.Boolean(value); break;
                case "enableprintatbottomofpage": section.PrintAtBottomOfPage = CrystalFormula.Boolean(value); break;
                case "enableunderlayfollowingsections" or "enableunderlaysection": section.UnderlayFollowingSections = CrystalFormula.Boolean(value); break;
                case "backgroundcolor": section.BackgroundColor = value is null or DBNull ? source.BackgroundColor : FormulaColor(value); break;
                default: _diagnostics.Add($"{section.Name}: conditional property '{condition.Key}' is not implemented."); break;
            }
        }
        if (endingOnly != true && only is null)
        {
            section.IsSuppressed = states.Area || states.Section;
            section.HideForDrillDown = states.AreaHidden || states.SectionHidden;
            if (section.RuntimeArea is { } area) section.RuntimeArea = area with { Suppressed = states.Area, Hidden = states.AreaHidden };
            if (!pageOnly) _suppression[(source.Id, row)] = states;
        }
        return section;
    }

    private ReportDesignerElement ApplyObjectConditions(ReportDesignerElement source, int row, bool pageOnly = false)
    {
        // Without page-dependent conditions a page-only evaluation copies the object unchanged (no indent, no highlight
        // rule): the source itself serves, and nothing downstream mutates an item's element in place (each site clones first).
        if (pageOnly && ConditionList(_layout.ObjectConditions, source.Id, true).Length == 0) return source;
        var element = source.CloneFor(source.SectionId, source.Name);
        element.Id = source.Id; element.SourceKey = source.SourceKey;
        element.LeftTwips = source.LeftTwips + (pageOnly ? 0 : HierarchicalIndent(source.SectionId, row)); element.TopTwips = source.TopTwips;
        if (!pageOnly && (PageSuppresses(_layout.ObjectConditions, source.Id) || MutableCondition(_layout.ObjectConditions, source.Id, "EnableSuppress"))) element.IsSuppressed = false;
        foreach (var condition in Conditions(_layout.ObjectConditions, source.Id, pageOnly))
        {
            if (_physicalPageSchedule && !_replayingPrint && NeedsPrintState(condition.Value)) continue;
            if (condition.Key.StartsWith("TextRun:", StringComparison.Ordinal))
            {
                var parts = condition.Key.Split(':', 3);
                var index = int.Parse(parts[1], CultureInfo.InvariantCulture);
                // DisplayString can replace the complete rich text object.
                if (index < element.Visual.Runs.Count)
                {
                    var run = element.Visual.Runs[index];
                    ApplyTextRunCondition(run, parts[2], ConditionValue(condition.Value, row, pageOnly, run.Binding), element.Name);
                }
                continue;
            }
            var value = ConditionValue(condition.Value, row, pageOnly, source.Binding);
            var fontCondition = condition.Key.ToLowerInvariant() is "color" or "fontcolor" or "bold" or "enablebold" or "italic" or "enableitalic" or "underline" or "enableunderline" or "size" or "fontsize" or "name" or "fontname" or "style";
            switch (condition.Key.ToLowerInvariant())
            {
                case "enablesuppress": element.IsSuppressed = CrystalFormula.Boolean(value); break;
                case "enablecangrow": element.CanGrow = CrystalFormula.Boolean(value); break;
                case "color": case "fontcolor": element.TextColor = FormulaColor(value); break;
                case "backgroundcolor": element.BackgroundColor = FormulaColor(value); break;
                case "bold": case "enablebold": element.Bold = CrystalFormula.Boolean(value); break;
                case "italic": case "enableitalic": element.Italic = CrystalFormula.Boolean(value); break;
                case "underline": case "enableunderline": element.Underline = CrystalFormula.Boolean(value); break;
                case "size": case "fontsize": element.FontSize = Math.Clamp(CrystalFormula.Number(value), 1, 300); break;
                case "name": case "fontname": element.FontFamily = value?.ToString() ?? "Arial"; break;
                case "style":
                    var style = value is string text ? text : (int)CrystalFormula.Number(value) switch
                    { 0 => "Regular", 1 => "Bold", 2 => "Italic", 3 => "BoldItalic", _ => throw new NotSupportedException("Unknown conditional font style.") };
                    element.Bold = style.Contains("bold", StringComparison.OrdinalIgnoreCase);
                    element.Italic = style.Contains("italic", StringComparison.OrdinalIgnoreCase);
                    break;
                case "textrotation":
                    var angle = CrystalFormula.Number(value);
                    if (angle is 0 or 90 or 270) element.TextRotation = (int)angle;
                    else _diagnostics.Add($"{element.Name}: unsupported text rotation '{angle}'.");
                    break;
                case "horizontalalignment": element.HorizontalAlignment = value?.ToString() ?? "Left"; break;
                case "bordercolor": element.Visual.BorderColor = FormulaColor(value); break;
                case "hasdropshadow": element.Visual.HasDropShadow = CrystalFormula.Boolean(value); break;
                case "linewidth": element.Visual.LineWidthTwips = Math.Max(0, (int)CrystalFormula.Number(value)); break;
                case "leftlinestyle": element.Visual.LeftLine = FormulaLine(value); break;
                case "rightlinestyle": element.Visual.RightLine = FormulaLine(value); break;
                case "toplinestyle": element.Visual.TopLine = FormulaLine(value); break;
                case "bottomlinestyle": element.Visual.BottomLine = FormulaLine(value); break;
                case "displaystring": element.Kind = "Text"; element.Text = Convert.ToString(value, CultureInfo.CurrentCulture) ?? ""; element.Visual.Runs.Clear(); break;
                case "ondemandcaption": element.Text = Convert.ToString(value, CultureInfo.CurrentCulture) ?? ""; break;
                case "subreportpreviewtabtext": element.SubreportTabText = Convert.ToString(value, CultureInfo.CurrentCulture) ?? ""; break;
                default: _diagnostics.Add($"{element.Name}: conditional property '{condition.Key}' is not implemented."); break;
            }
            if (fontCondition)
                foreach (var run in element.Visual.Runs)
                    switch (condition.Key.ToLowerInvariant())
                    {
                        case "color": case "fontcolor": run.Color = element.TextColor; break;
                        case "bold": case "enablebold": run.Bold = element.Bold; break;
                        case "italic": case "enableitalic": run.Italic = element.Italic; break;
                        case "underline": case "enableunderline": run.Underline = element.Underline; break;
                        case "size": case "fontsize": run.FontSize = element.FontSize; break;
                        case "name": case "fontname": run.FontFamily = element.FontFamily; break;
                        case "style": run.Bold = element.Bold; run.Italic = element.Italic; break;
                    }
        }
        var rule = element.HighlightRule;
        if (rule.Enabled && !pageOnly)
        {
            var field = string.IsNullOrWhiteSpace(rule.FieldName) ? element.Binding : rule.FieldName;
            if (!field.StartsWith('{')) field = "{" + field + "}";
            if (_physicalPageSchedule && !_replayingPrint && NeedsPrintState(field)) return element;
            var value = Value(field, row);
            object? right = rule.Value;
            if (value is not string && decimal.TryParse(rule.Value, NumberStyles.Any, CultureInfo.CurrentCulture, out var number)) right = number;
            var compare = CrystalFormula.Compare(value, right);
            var matches = rule.Operator.ToLowerInvariant() switch
            {
                "is equal to" or "=" => compare == 0, "is not equal to" or "<>" => compare != 0,
                "is greater than" or ">" => compare > 0, "is less than" or "<" => compare < 0,
                "is greater than or equal to" or ">=" => compare >= 0, "is less than or equal to" or "<=" => compare <= 0,
                "contains" => value?.ToString()?.Contains(rule.Value, StringComparison.OrdinalIgnoreCase) == true,
                _ => throw new NotSupportedException($"Highlight operator '{rule.Operator}' is not implemented.")
            };
            if (matches)
            {
                element.TextColor = rule.TextColor; element.BackgroundColor = rule.BackgroundColor;
                if (rule.FontStyle != "Default") { element.Bold = rule.FontStyle.Contains("Bold", StringComparison.OrdinalIgnoreCase); element.Italic = rule.FontStyle.Contains("Italic", StringComparison.OrdinalIgnoreCase); }
                if (rule.BorderStyle != "Default border style") element.Visual.TopLine = element.Visual.BottomLine = element.Visual.LeftLine = element.Visual.RightLine = rule.BorderStyle;
            }
        }
        return element;
    }

    private string PagedParagraph(ReportDesignerElement element, string[] values, int page, int count, bool repeated)
    {
        var index = 0;
        return ReportObjectRenderer.Content(element, resolveRun: _ =>
            ResolvePageText(values[index++].Replace(_pageToken, page.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace(_countToken, count.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal), page, count, repeated, plainText: true));
    }

    // furniture: the band prints inside the page header or footer of physicalPage (a subreport's section there).
    private Band ForPage(Band source, int page, int count, bool repeated = false, int physicalPage = 0, int? objectPage = null, bool furniture = false)
    {
        if (source.EvaluationOnly) return source;
        source = ApplyPrintedItems(source, physicalPage, repeated || furniture);
        var sectionOwner = source.Owner ?? this;
        var previousPage = sectionOwner._formulaPage; var previousCount = sectionOwner._formulaPages; var previousRepeat = sectionOwner._repeatedHeader;
        // Box the page numbers once per band, not once per object.
        object pageBox = page, countBox = count, objectPageBox = objectPage is { } explicitPage ? explicitPage : pageBox;
        var pageText = page.ToString(CultureInfo.InvariantCulture);
        var countText = count.ToString(CultureInfo.InvariantCulture);
        try
        {
            sectionOwner._formulaPage = pageBox; sectionOwner._formulaPages = countBox; sectionOwner._repeatedHeader = repeated;
            var occurrence = repeated || furniture || source.Section.Kind is "PageHeader" or "PageFooter" ? physicalPage : 0;
            var hasFormat = _state.PrintedSections.TryGetValue(new(sectionOwner, source.Section.Id, source.Row, occurrence), out var format);
            var section = sectionOwner.ApplySectionConditions(source.Section, source.Row, true, allowShared: !hasFormat);
            if (hasFormat) format!.Apply(section);
            var items = new List<Item>(source.Items.Count);
            foreach (var item in source.Items)
            {
                var owner = item.Owner ?? this;
                var oldPage = owner._formulaPage; var oldCount = owner._formulaPages; var oldRepeat = owner._repeatedHeader;
                try
                {
                    owner._formulaPage = objectPageBox; owner._formulaPages = countBox; owner._repeatedHeader = repeated;
                    var element = owner.ApplyObjectConditions(item.Element, item.Row, true);
                    var resized = element.CanGrow != item.Element.CanGrow || element.FontSize != item.Element.FontSize || element.FontFamily != item.Element.FontFamily;
                    if (resized && _textMetrics is null) _diagnostics.Add($"{element.Name}: page-dependent font/CanGrow uses approximate font measurement.");
                    var richChanged = element.Visual.Runs.Count > 0 && owner.ConditionList(owner._layout.ObjectConditions, element.Id, true).Length > 0;
                    var replacesText = owner.ConditionList(owner._layout.ObjectConditions, element.Id, true)
                        .Any(c => c.Key.Equals("DisplayString", StringComparison.OrdinalIgnoreCase));
                    var template = item.TemplateHtml ?? item.Html;
                    var duplicateValue = item.DuplicateValue;
                    var html = item.ParagraphValues is { } values && element.Visual.Runs.FirstOrDefault()?.Paragraph is not null
                        ? owner.PagedParagraph(element, values, page, count, repeated)
                        : richChanged && owner._physicalPageSchedule && element.Visual.Runs[0].Paragraph is null
                        ? RestylePrintedRuns(template, element)
                        : replacesText || richChanged || element.Text != item.Element.Text || element.Kind != item.Element.Kind
                            ? owner.CaptureFieldContent(element, item.Row).Html : template;
                    if (SuppressesDuplicates(element) && owner.DependsOn(element.Binding, true) && !owner._physicalPageSchedule)
                        (html, duplicateValue) = owner.CaptureFieldContent(element, item.Row);
                    html = html.Replace(_pageToken, pageText, StringComparison.Ordinal).Replace(_countToken, countText, StringComparison.Ordinal);
                    if (!ReferenceEquals(owner, this))
                        html = html.Replace(owner._pageToken, pageText, StringComparison.Ordinal).Replace(owner._countToken, countText, StringComparison.Ordinal);
                    html = ResolvePageValues(html, page, count, repeated);
                    items.Add(item with { Element = element, Html = html, TemplateHtml = template, Measurement = resized || html != item.Html ? -2 : item.Measurement, DuplicateValue = duplicateValue });
                }
                finally { owner._formulaPage = oldPage; owner._formulaPages = oldCount; owner._repeatedHeader = oldRepeat; }
            }
            var hidden = _state.PrintedVisibility.TryGetValue(new(sectionOwner, source.Section.Id, source.Row, occurrence), out var visible) && !visible;
            return source with { Section = section, Items = items, Suppressed = !sectionOwner.Visible(section) || hidden, RepeatedHeader = repeated };
        }
        finally { sectionOwner._formulaPage = previousPage; sectionOwner._formulaPages = previousCount; sectionOwner._repeatedHeader = previousRepeat; }
    }
    private void ApplyTextRunCondition(ReportTextRun run, string property, object? value, string objectName)
    {
        switch (property.ToLowerInvariant())
        {
            case "color": case "fontcolor": run.Color = FormulaColor(value); break;
            case "bold": case "enablebold": run.Bold = CrystalFormula.Boolean(value); break;
            case "italic": case "enableitalic": run.Italic = CrystalFormula.Boolean(value); break;
            case "underline": case "enableunderline": run.Underline = CrystalFormula.Boolean(value); break;
            case "size": case "fontsize": run.FontSize = Math.Clamp(CrystalFormula.Number(value), 1, 300); break;
            case "name": case "fontname": run.FontFamily = value?.ToString() ?? "Arial"; break;
            case "style":
                var style = value is string text ? text : (int)CrystalFormula.Number(value) switch
                { 0 => "Regular", 1 => "Bold", 2 => "Italic", 3 => "BoldItalic", _ => throw new NotSupportedException("Unknown conditional font style.") };
                run.Bold = style.Contains("bold", StringComparison.OrdinalIgnoreCase);
                run.Italic = style.Contains("italic", StringComparison.OrdinalIgnoreCase);
                break;
            default: _diagnostics.Add($"{objectName}: text-run conditional property '{property}' is not implemented."); break;
        }
    }

    private static string FormulaColor(object? value)
    {
        if (value is string color) return ReportObjectRenderer.Color(color, "#000000");
        var rgb = (int)CrystalFormula.Number(value);
        if (rgb == -1) return "transparent";
        return $"#{rgb & 255:x2}{(rgb >> 8) & 255:x2}{(rgb >> 16) & 255:x2}";
    }
    private static string FormulaLine(object? value) => value is string name ? name : (int)CrystalFormula.Number(value) switch
    { 0 => "NoLine", 1 => "Single", 2 => "Double", 3 => "Dash", 4 => "Dot", _ => throw new NotSupportedException("Unknown conditional border line style.") };

    private sealed record SubreportLinkState(ReportLayoutSession Owner, string Section, int Row, string Element, List<ReportLayoutParameterLink> Links, object?[] Values);
    private SubreportLinkState? _link;
    private static object?[]? Multiple(object? value) => value is string or byte[] or null or DBNull || value is not System.Collections.IEnumerable items ? null : items.Cast<object?>().ToArray();
    // SQL binds a parameter by its identifier name ("Pm-Orders.Number" binds as @PmOrdersNumber; formulas keep the Crystal name).
    // A multi-value entry cannot bind as one value: "= @Name" becomes IN (@Name_0, ...) on a copy of the query (the prepared request
    // binds it as one value past the parameter limit), one value binds as itself and no value binds NULL (nothing matches, as in Crystal).
    private static (ReportDefinition Query, Dictionary<string, object> Bound) SqlQuery(ReportDefinition query, IReadOnlyDictionary<string, object> parameters)
    {
        query.PositionedSqlSelection?.ValidateUnexpandedLists(parameters);
        var scalars = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in parameters)
        {
            var name = new string(key.Where(character => char.IsLetterOrDigit(character) || character == '_').ToArray());
            if (name.Length == 0) continue;
            var items = Multiple(value)?.Where(item => item is not (null or DBNull)).ToArray();
            if (items is null) scalars[name] = value;
            else if (items.Length == 0) scalars[name] = DBNull.Value;
            else if (items.Length == 1) scalars[name] = items[0]!;
            else lists[name] = items.Select(item => Convert.ToString(item, CultureInfo.InvariantCulture) ?? "").ToArray();
        }
        if (lists.Count == 0) return (query, scalars);
        var copy = new ReportDefinition { Sql = query.Sql, Title = query.Title, ReportId = query.ReportId, Parameters = query.Parameters.ToList(),
            FixedParameters = query.FixedParameters, PositionedLayout = query.PositionedLayout, PositionedSqlSelection = query.PositionedSqlSelection?.Clone(),
            PositionedIntegerSelection = query.CopyIntegerSelectionForSql(query.Sql), PositionedTextSelection = query.CopyTextSelectionForSql(query.Sql) };
        return (copy, MultiValueParameterRewriter.Apply(copy, lists, scalars));
    }
    // Equality under CrystalFormula.Compare; same-kind text, number and date values use a set instead of a scan.
    private static Func<object?, bool> LinkMatcher(object? expected)
    {
        var choices = (Multiple(expected) ?? [expected]).Where(choice => choice is not (null or DBNull)).Cast<object>().ToArray();
        static bool Numeric(object? value) => value is byte or sbyte or short or ushort or int or uint or long or ulong or decimal;
        var texts = choices.All(c => c is string) ? new HashSet<string>(choices.Cast<string>(), StringComparer.OrdinalIgnoreCase) : null;
        var numbers = choices.All(Numeric) ? choices.Select(CrystalFormula.Number).ToHashSet() : null;
        var dates = choices.All(c => c is DateTime) ? choices.Cast<DateTime>().ToHashSet() : null;
        return actual => actual switch
        {
            null or DBNull => false,
            string text when texts is not null => texts.Contains(text),
            DateTime date when dates is not null => dates.Contains(date),
            _ when numbers is not null && Numeric(actual) => numbers.Contains(CrystalFormula.Number(actual)),
            _ => choices.Any(choice => CrystalFormula.Compare(actual, choice) == 0)
        };
    }
    private static bool SameLinkValue(object? left, object? right) =>
        Multiple(left) is { } a ? Multiple(right) is { } b && a.Length == b.Length && a.Zip(b).All(p => SameLinkValue(p.First, p.Second))
            : left is null or DBNull ? right is null or DBNull : right is not (null or DBNull) && Multiple(right) is null && CrystalFormula.Compare(left, right) == 0;
    private bool Resolvable(string reference) => reference.Trim() is var name && (_layout.Formulas.ContainsKey(name) || _layout.FormulaErrors.ContainsKey(name) || _layout.RunningTotals.ContainsKey(name)
        || _layout.GroupNames.ContainsKey(name) || _layout.Bindings.ContainsKey(name) || _layout.Summaries.ContainsKey(name) || IsParameter(name) || IsSpecial(name));

    /// <summary>Subreport objects whose query failed with an accepted error, by element id, with the error's message.</summary>
    private readonly Dictionary<string, string> _subreportErrors = new(StringComparer.Ordinal);

    private static bool SameSubreportQuery(ReportDefinition definition, Dictionary<string, object> parameters, List<(string Alias, object? Value)> filters,
        ReportDefinition otherDefinition, Dictionary<string, object> otherParameters, List<(string Alias, object? Value)> otherFilters) =>
        ReferenceEquals(definition, otherDefinition) && filters.SequenceEqual(otherFilters)
        && parameters.Count == otherParameters.Count && parameters.All(p => otherParameters.TryGetValue(p.Key, out var value) && Equals(p.Value, value));

    /// <summary>The subreport object prints <paramref name="message"/> in place of its records (ReportPositionedLayout.CreateBand);
    /// the run lists it once per object in its diagnostics and its <see cref="ReportLayoutResult.SubreportErrors"/>.</summary>
    private ReportLayoutSession? SubreportQueryFailed(ReportDesignerElement element, string message)
    {
        if (_subreportErrors.TryAdd(element.Id, message))
            _diagnostics.Add($"{element.Name}: subreport '{element.SubreportName}' did not run: {message}");
        if (!_state.SubreportErrors.Any(error => error.ElementId == element.Id && error.Message == message))
            _state.SubreportErrors.Add(new(element.Id, element.Name, element.SubreportName, message));
        return null;
    }

    /// <summary>What a subreport object whose query failed prints in place of its records, or null.</summary>
    private string? SubreportErrorHtml(ReportDesignerElement element) => _subreportErrors.TryGetValue(element.Id, out var message)
        ? "<span class=\"fx-report-subreport-error\" style=\"color:#b00020;font-style:italic\">[Subreport error: " + System.Net.WebUtility.HtmlEncode(message) + "]</span>"
        : null;

    // How deep inline subreports nest below the report that prints them: a session at this depth prints none.
    private const int MaxSubreportDepth = 8;

    // run: the subreport's records and parameters, already read for this row.
    private ReportLayoutSession? CreateInlineSubreport(ReportDesignerElement element, int row, bool initializePrintContext = false, SubreportRun? run = null)
    {
        if (!_layout.Subreports.TryGetValue(element.Id, out var subreport))
        { _diagnostics.Add($"{element.Name}: subreport is on-demand or its definition is unavailable."); return null; }
        if (_executeSubreport is null)
        { _diagnostics.Add($"{element.Name}: an inline subreport data executor is required."); return null; }
        if (_depth >= MaxSubreportDepth || ++_state.Instances > 10000) throw new InvalidDataException("Inline subreport instance/nesting limit exceeded.");
        run ??= ResolveSubreportRun(element, subreport, row);
        if (run is null) return null;
        var child = new ReportLayoutSession(subreport.Definition.PositionedLayout!, run.Data, run.Parameters, _executeSubreport, _state, _depth + 1, this, run.Selections,
            initializePrintContext: initializePrintContext)
            { _link = new(this, element.SectionId, row, element.Name, subreport.Links, run.Values) };
        if (child._layout.Document.Sections.Any(s => s.ResetPageNumberAfter) || child._layout.Areas.Values.Any(a => a.ResetPageNumberAfter))
            _diagnostics.Add(element.Name + ": inline subreport page-number resets cannot reset the parent report's physical pagination.");
        foreach (var diagnostic in subreport.Definition.RuntimeDiagnostics.Concat(child._diagnostics)) _diagnostics.Add(element.Name + ": " + diagnostic);
        return child;
    }

    private sealed record SubreportRun(DataTable Data, Dictionary<string, object> Parameters, List<(string Field, object? Value)> Selections, object?[] Values);

    /// <summary>Binds the subreport's links for <paramref name="row"/> and reads its records (one query per distinct link values);
    /// null when the host accepted the query's failure, which the object then prints.</summary>
    private SubreportRun? ResolveSubreportRun(ReportDesignerElement element, ReportLayoutSubreport subreport, int row)
    {
        if (_executeSubreport is null) throw new InvalidOperationException($"{element.Name}: a subreport data executor is required.");
        var parameters = new Dictionary<string, object>(_parameters, StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in subreport.Definition.Parameters)
            if (!parameters.ContainsKey(parameter.Name) && !string.IsNullOrEmpty(parameter.DefaultValue)) parameters[parameter.Name] = parameter.DefaultValue;
        var filters = new List<(string Alias, object? Value)>();
        var selections = new List<(string Field, object? Value)>();
        var childLayout = subreport.Definition.PositionedLayout!;
        var values = new object?[subreport.Links.Count];
        for (var index = 0; index < subreport.Links.Count; index++)
        {
            // Crystal passes the main field, formula or (multi-value) parameter to {?Pm-...}; the optional
            // subreport field adds "{child} = {?Pm-...}" to the subreport's record selection.
            var link = subreport.Links[index];
            if (!Resolvable(link.MainField))
                throw new InvalidDataException($"{element.Name}: subreport link source '{link.MainField}' is not a field, formula or parameter of the main report.");
            var value = values[index] = Value(link.MainField, row);
            if (link.Parameter.Length > 0) parameters[link.Parameter] = value ?? DBNull.Value;
            if (link.ChildField.Length == 0) continue;
            if (childLayout.Bindings.TryGetValue(link.ChildField, out var alias)) filters.Add((alias, value));
            else if (childLayout.Formulas.ContainsKey(link.ChildField)) selections.Add((link.ChildField, value));
            else throw new InvalidDataException($"{element.Name}: subreport link '{link.MainField}' -> '{{?{link.Parameter}}}' selects on '{link.ChildField}', which is not a field or formula of subreport '{element.SubreportName}'.");
        }
        var cached = _state.Queries.FirstOrDefault(q => SameSubreportQuery(q.Definition, q.Parameters, q.Filters, subreport.Definition, parameters, filters));
        var (data, filtered) = (cached.Data, cached.Filtered);
        if (data is null)
        {
            // A failure the run accepted is not sent again: page furniture prepared for every row, repeated
            // instances and drill views of the run print the same error.
            var failed = _state.FailedQueries.FirstOrDefault(q => SameSubreportQuery(q.Definition, q.Parameters, q.Filters, subreport.Definition, parameters, filters));
            if (failed.Message is not null) { SubreportQueryFailed(element, failed.Message); return null; }
            var (query, bound) = SqlQuery(subreport.Definition, parameters);
            if (filters.Count > 0)
            {
                var predicates = new List<string>();
                if (bound.Keys.Any(k => k.StartsWith("__fxSubreport", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Report parameter conflicts with the reserved subreport parameter prefix.");
                // A list link binds per member; a request past the parameter limit reads it back from one value per SQL type.
                var links = new List<ReportSqlList>();
                for (var index = 0; index < filters.Count; index++)
                {
                    var key = "__fxSubreport" + index;
                    var column = $"[__fxInline].[{filters[index].Alias.Replace("]", "]]", StringComparison.Ordinal)}]";
                    if (Multiple(filters[index].Value) is { } choices)
                    {
                        var names = choices.Select((_, choice) => key + "_" + choice).ToArray();
                        for (var choice = 0; choice < choices.Length; choice++) bound[names[choice]] = choices[choice] ?? DBNull.Value;
                        var predicate = choices.Length == 0 ? "1 = 0" : column + " IN (" + string.Join(", ", names.Select(name => "@" + name)) + ")";
                        predicates.Add(predicate);
                        if (choices.Length > 1)
                            links.Add(new ReportSqlList(key, choices.Select(choice => Convert.ToString(choice, System.Globalization.CultureInfo.InvariantCulture) ?? "").ToArray(), null, false) { Typed = choices });
                    }
                    else { bound[key] = filters[index].Value ?? DBNull.Value; predicates.Add(column + " = @" + key); }
                }
                var wrappedSql = "SELECT * FROM (" + query.Sql + ") AS [__fxInline] WHERE " + string.Join(" AND ", predicates);
                query = new ReportDefinition { Sql = wrappedSql,
                    Title = query.Title, ReportId = query.ReportId, Parameters = query.Parameters, FixedParameters = query.FixedParameters, PositionedLayout = query.PositionedLayout,
                    PositionedSqlSelection = query.PositionedSqlSelection?.Clone(), PositionedIntegerSelection = query.CopyIntegerSelectionForSql(wrappedSql),
                    PositionedTextSelection = query.CopyTextSelectionForSql(wrappedSql), SqlLists = [.. query.SqlLists, .. links] };
            }
            try { data = _executeSubreport(query, bound); }
            catch (Exception error) when (error is not OperationCanceledException && _state.TolerateSubreportQueryError?.Invoke(error) == true)
            {
                // The host accepts this failure (TolerateSubreportQueryError): the main report still prints and
                // the subreport object shows the reason. Every other failure, and every failure without the
                // option, ends the run as before.
                _state.FailedQueries.Add((subreport.Definition, parameters, filters, error.Message));
                SubreportQueryFailed(element, error.Message); return null;
            }
            if (data.Rows.Count > 100000) throw new InvalidDataException("Subreport exceeds the 100,000-row limit.");
            _state.QueryRows += data.Rows.Count;
            if (_state.QueryRows > 250000) throw new InvalidDataException("Inline subreport queries exceed the 250,000-row combined limit.");
            // Identical query and link values give identical rows; later instances reuse the filtered table.
            filtered = data.Clone();
            var matches = filters.Select(f => (f.Alias, Match: data.Columns.Contains(f.Alias) || data.Rows.Count == 0 ? LinkMatcher(f.Value)
                : throw new InvalidDataException($"Subreport link column '{f.Alias}' is missing."))).ToArray();
            foreach (DataRow candidate in data.Rows)
                if (matches.All(f => f.Match(candidate[f.Alias]))) filtered.ImportRow(candidate);
            _state.Queries.Add((subreport.Definition, parameters, filters, data, filtered));
        }
        return new(filtered, parameters, selections, values);
    }

    /// <summary>Runs the on-demand subreport printed by the object <paramref name="elementId"/>, for the record of <paramref name="row"/>
    /// named in its caption's payload, as a report of its own: its links bind as for an inline subreport, with this run's parameters.</summary>
    public ReportLayoutSession CreateOnDemandSubreport(string elementId, int row)
    {
        var element = _layout.Document.Elements.FirstOrDefault(e => e.Id == elementId && e.Kind == "Subreport")
            ?? throw new InvalidOperationException("The on-demand subreport does not belong to this report run.");
        if (!_layout.OnDemandSubreports.TryGetValue(elementId, out var subreport))
            throw new InvalidOperationException($"{element.Name}: the on-demand subreport definition is unavailable.");
        if (_executeSubreport is null) throw new InvalidOperationException($"{element.Name}: a subreport data executor is required.");
        if (row < 0 || row >= _rows.Length) throw new ArgumentOutOfRangeException(nameof(row));
        var saved = CaptureVariables();
        var cache = new Dictionary<(string Name, int Row), object?>(_bandFormulaCache);
        try
        {
            // Use the clicked occurrence, not the final row's variables. A child owns its copy so
            // opening it cannot overwrite another drill tab or the parent report's print state.
            RestoreVariables(_onDemandVariables.GetValueOrDefault((elementId, row)) ?? _rowAfter.GetValueOrDefault(row) ?? saved);
            _bandFormulaCache.Clear();
            var run = ResolveSubreportRun(element, subreport, row)
                ?? throw new InvalidDataException(_subreportErrors.GetValueOrDefault(element.Id) ?? $"{element.Name}: the subreport query failed.");
            var state = new RuntimeState { PrintTime = _printTime, TolerateSubreportQueryError = _state.TolerateSubreportQueryError, FailedQueries = _state.FailedQueries };
            foreach (var value in _state.Shared) state.Shared.Add(value.Key, value.Value);
            return new ReportLayoutSession(subreport.Definition.PositionedLayout!, run.Data, run.Parameters, _executeSubreport,
                state, 0, null, run.Selections);
        }
        finally
        {
            RestoreVariables(saved);
            _bandFormulaCache.Clear();
            foreach (var value in cache) _bandFormulaCache.Add(value.Key, value.Value);
        }
    }
}
