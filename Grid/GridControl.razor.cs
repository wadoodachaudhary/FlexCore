using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Fx.ControlKit;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Fx.ControlKit.Grid;

public partial class GridControl<TValue> : FlexControlBase, IGridOwner, IAsyncDisposable
{
    protected override string? ResolveControlIdentifier()
    {
        if (!string.IsNullOrWhiteSpace(Tag))
            return Tag.Trim();
        if (!string.IsNullOrWhiteSpace(Id))
            return Id.Trim();
        if (!string.IsNullOrWhiteSpace(Title))
            return Title.Trim();
        if (!string.IsNullOrWhiteSpace(Data))
            return Data.Trim();
        return typeof(TValue).Name;
    }

    private void LogGridAction(string action, string? value = null, string? detail = null) =>
        RecordControlAction(action, value, detail);

    private void LogGridCellSave(string field, object? value, int targetCount = 1)
    {
        var isSensitive = field.Contains("Password", StringComparison.OrdinalIgnoreCase)
                          || field.Contains("Secret", StringComparison.OrdinalIgnoreCase);
        var formatted = isSensitive ? "[REDACTED]" : value?.ToString();
        var detail = targetCount > 1 ? $"{field} ({targetCount} cells)" : field;
        RecordControlAction("CellSaved", $"{field}={formatted}", detail);
    }

    void IGridOwner.RegisterColumnsContainer(GridColumnsBase container)
    {
        var changed = !ReferenceEquals(_columnsContainer, container);
        _columnsContainer = container;
        _autoWidthPending = true;
        if (changed)
            QueueColumnsChangedRender();
    }

    void IGridOwner.UnregisterColumnsContainer(GridColumnsBase container)
    {
        // On a @key swap the NEW container has already overwritten the field in
        // this same batch — the dying container's late call must not clobber it.
        if (!ReferenceEquals(_columnsContainer, container))
            return;

        _columnsContainer = null;
        _autoWidthPending = true;
        QueueColumnsChangedRender();
    }

    void IGridOwner.NotifyColumnsChanged()
    {
        _autoWidthPending = true;
        QueueColumnsChangedRender();
    }

    void IGridOwner.NotifyColumnsCompleted(int generation)
    {
        // Post-batch bookkeeping only (see IGridOwner) — a redraw here would
        // ship the columns in a second wire batch. Duplicate completions for
        // the same generation are dropped.
        if (generation == _completedColumnsGeneration)
            return;
        _completedColumnsGeneration = generation;
    }

    private int _completedColumnsGeneration;

    // Column-registration redraws share one queued render: registrations
    // arriving before the queued render executes coalesce into a single
    // StateHasChanged, so a grid mount ships one batch, not one per column.
    private bool _columnsChangedRenderQueued;

    private void QueueColumnsChangedRender()
    {
        // VB6 Redraw = flexRDNone: between BeginUpdate and EndUpdate the grid's
        // COLUMN-driven self-renders are held. This is the ONLY gated channel —
        // input, selection, batch-edit and virtualization renders go through
        // EventCallback / direct InvokeAsync(StateHasChanged) and never pass
        // here, so the two historical render-suppression regressions (typed
        // chars committed blank; dead multi-select) cannot recur through this.
        if (_columnUpdateDepth > 0)
            return;

        if (_columnsChangedRenderQueued)
            return;
        _columnsChangedRenderQueued = true;
        _ = InvokeAsync(() =>
        {
            _columnsChangedRenderQueued = false;
            StateHasChanged();
        });
    }

    // ── In-place column mutation (VB6 Redraw = flexRDNone … flexRDBuffered) ──
    // Wrap a column-set swap in BeginUpdate/EndUpdateAsync and the whole
    // teardown-free mutation ships as ONE wire batch / one visible paint:
    //
    //     grid.BeginUpdate();
    //     _layout = Layouts[name];                    // host state drives the foreach
    //     await grid.EndUpdateAsync(_layout.Fields);  // adds/removes converge, order applied
    //
    // Line-for-line VB6 ports can use the bare pair; prefer the exception-safe
    //     await using (grid.SuspendRedraw(_layout.Fields)) { _layout = …; }
    // A bare BeginUpdate MUST be balanced (try/finally): a leaked depth keeps
    // suppressing column renders until the grid is disposed.

    private int _columnUpdateDepth;
    private List<string>? _pendingColumnOrder;
    private TaskCompletionSource? _columnUpdateFlushTcs;

    /// <summary>Suspends column-driven grid renders (VB6 <c>Redraw = flexRDNone</c>).
    /// Nesting counts like VB6 Redraw pairs; only the outermost EndUpdateAsync flushes.</summary>
    public void BeginUpdate() => _columnUpdateDepth++;

    /// <summary>Ends a BeginUpdate window (VB6 <c>Redraw = flexRDBuffered</c>): re-renders
    /// ChildContent once so added/removed GridColumns converge in place, applies
    /// <paramref name="finalColumnOrder"/> (new fields otherwise APPEND — Blazor gives the
    /// registration protocol no order information), and completes when the batch carrying
    /// the final column set has rendered. Unbalanced calls at depth 0 are a no-op.</summary>
    public async Task EndUpdateAsync(IEnumerable<string>? finalColumnOrder = null)
    {
        if (_columnUpdateDepth == 0)
            return;

        _columnUpdateDepth--;
        if (_columnUpdateDepth > 0)
            return;

        _pendingColumnOrder = finalColumnOrder?.ToList();
        // A stale editor one-shot must not eat the flush render (and with it the
        // completion below).
        _suppressNextRenderOnce = false;
        _autoWidthPending = true;
        _columnUpdateFlushTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushed = _columnUpdateFlushTcs.Task;
        QueueColumnsChangedRender();
        await flushed;
    }

    /// <summary>Exception-safe wrapper over BeginUpdate/EndUpdateAsync:
    /// <c>await using (grid.SuspendRedraw(fields)) { …mutate… }</c>.</summary>
    public ColumnUpdateScope SuspendRedraw(IEnumerable<string>? finalColumnOrder = null)
        => new(this, finalColumnOrder);

    public sealed class ColumnUpdateScope : IAsyncDisposable
    {
        private readonly GridControl<TValue> _grid;
        private readonly IEnumerable<string>? _order;
        public ColumnUpdateScope(GridControl<TValue> grid, IEnumerable<string>? order)
        {
            _grid = grid;
            _order = order;
            _grid.BeginUpdate();
        }
        public ValueTask DisposeAsync() => new(_grid.EndUpdateAsync(_order));
    }

    // Runs at the top of every render pass (BeginGridRenderPass), BEFORE the
    // pass reads the column list — so the paint that shows a converged column
    // set already shows it ordered, with positional selection state cleared and
    // instance-keyed caches invalidated. Doing this in NotifyColumnsCompleted
    // instead would be too late: completion fires AFTER the paint (post-ack on
    // Blazor Server) with no render allowed from it.
    private void SyncPendingColumnStructure()
    {
        var container = _columnsContainer;
        if (container == null)
            return;

        // Apply the target order only once the column set has actually CONVERGED
        // to it. The flush pass renders the grid markup BEFORE its ChildContent
        // re-executes, so at this hook's first run the container still holds the
        // OUTGOING fields — reordering against those scrambles mid-transition
        // (measured: L1->L2 painted Code,Sku,Price,Vendor). Once every pending
        // field is registered, reorder in the pass about to paint it.
        if (_pendingColumnOrder != null)
        {
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var col in container.Columns)
                if (!string.IsNullOrEmpty(col.Field))
                    live.Add(col.Field);

            var converged = true;
            foreach (var field in _pendingColumnOrder)
                if (!live.Contains(field)) { converged = false; break; }

            if (converged)
            {
                container.ReorderColumns(_pendingColumnOrder);
                _pendingColumnOrder = null;
            }
        }

        if (container.TakeShapeChanged())
        {
            // _selectedCells/_activeCell/_batchEditRowIndex are POSITIONAL
            // (RowIndex, CellIndex into VisibleColumns): an added or removed
            // column silently retargets them at a DIFFERENT field — mass-edit
            // fan-out would write the wrong column. Clear cells, keep rows.
            ClearTransientSelectionState(clearRows: false);
            PruneColumnStatesToCurrentFields(container);
            InvalidateBlazorServerOptimizationCaches();
        }
        else if (container.TakeInstanceReplaced())
        {
            // Same Field, new instance: position and selection are unaffected,
            // but _optimizedDisplayValueCache is keyed by GridColumn IDENTITY —
            // stale-instance entries would serve old cell text and leak.
            InvalidateBlazorServerOptimizationCaches();
        }
    }

    // A removed column's ColumnState would keep its sort/filter transforming the
    // view forever (and permanently disable the flat-untransformed fast path) —
    // a ghost the old @key teardown never produced. Hidden columns keep state:
    // pruning keys on membership, not visibility.
    private void PruneColumnStatesToCurrentFields(GridColumnsBase container)
    {
        if (_columnStates.Count == 0)
            return;

        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in container.Columns)
            if (!string.IsNullOrEmpty(col.Field))
                live.Add(col.Field);

        List<string>? dead = null;
        foreach (var key in _columnStates.Keys)
            if (!live.Contains(key))
                (dead ??= new List<string>()).Add(key);

        if (dead != null)
            foreach (var key in dead)
            {
                _columnStates.Remove(key);
                RemoveSortPriority(key);
            }
    }

    // ── Injectables ─────────────────────────────────────────────────────
    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;

    [CascadingParameter] private PageNavigationContext? PageNavigationContext { get; set; }

    [CascadingParameter] private PopupFocusScope? PopupFocusScope { get; set; }

    // ── Parameters ───────────────────────────────────────────────────────

    [Parameter] public IEnumerable<TValue>? DataSource { get; set; }
    [Parameter] public RenderFragment? ChildContent { get; set; }
    /// <summary>CssClass token for heavily-editable grids: one light grey for
    /// every selection visual (single/multi, row/cell) instead of the
    /// light-blue row default.</summary>
    public const string EditableSelectionThemeCssClass = "fx-grid-editable-selection";
    /// <summary>CssClass token for VB6-style grids whose active/editing cell stays flat.</summary>
    public const string FlatCellFocusCssClass = "fx-grid-flat-cell-focus";

    [Parameter] public string? Height { get; set; }
    [Parameter] public string? Width { get; set; }
    [Parameter] public GridWidthMode WidthMode { get; set; } = GridWidthMode.FillAvailable;
    /// <summary>Fits visible columns to the container width using content best fit combined
    /// with proportional increase or decrease, and marks Page Width checked in the header menu.</summary>
    [Parameter] public bool PageWidth { get; set; }
    [Parameter] public EventCallback<bool> PageWidthChanged { get; set; }
    /// <summary>Sizes the visible columns to their content when the grid first shows them, as the header menu's
    /// Best Fit All Columns does, so the table is as wide as its columns rather than the page. The grid keeps its
    /// <see cref="WidthMode"/> for its scroll area (leave it FillAvailable so the scroll area spans the host),
    /// and its table takes the FitColumns mode the menu's Best Fit gives whenever no other mode is chosen. The fit
    /// waits until the grid is laid out (a grid in a hidden tab is fitted when it is shown), is made again once
    /// when the first rows arrive after a fit without rows and when the whole column set is replaced, and is not
    /// saved as the user's widths. Page Width, when on, takes precedence; a width the user sets (a drag, the
    /// header menu) and one restored from <see cref="PersistenceKey"/> settings or <see cref="SetStateAsync"/>
    /// keeps its column out of the fit.</summary>
    [Parameter] public bool BestFitOnLoad { get; set; }
    public bool IsPageWidth => _runtimePageWidth ?? PageWidth;
    internal GridWidthMode EffectiveWidthMode => IsPageWidth ? GridWidthMode.FillAvailable : (_runtimeWidthMode ?? DeclaredTableWidthMode);
    // A BestFitOnLoad table stays as wide as its columns when a reset clears the chosen mode; the scroll area keeps
    // the declared WidthMode (the fit-columns class needs WidthMode itself to be FitColumns).
    private GridWidthMode DeclaredTableWidthMode =>
        BestFitOnLoad && WidthMode == GridWidthMode.FillAvailable ? GridWidthMode.FitColumns : WidthMode;
    [Parameter] public bool EnableViewportSafeSizing { get; set; } = true;
    [Parameter] public string ViewportSafeMaxWidth { get; set; } = "";
    [Parameter] public string ViewportSafeMaxHeight { get; set; } = "";
    [Parameter] public EventCallback<MouseEventArgs> OnContextMenu { get; set; }
    [Parameter] public bool PreventDefaultContextMenu { get; set; }
    [Parameter] public bool StopContextMenuPropagation { get; set; }
    /// <summary>
    /// Adds a header-height scrollbar gutter so legacy picker grids look like
    /// the vertical scrollbar starts at the header instead of the first data row.
    /// </summary>
    [Parameter] public bool ExtendVerticalScrollbarIntoHeader { get; set; }
    [Parameter] public int RowHeight { get; set; }
    /// <summary>
    /// Allows end users to resize rows with a row-edge handle. Defaults off so
    /// existing application grids keep their current behavior unless they opt in.
    /// </summary>
    [Parameter] public bool AllowRowResizing { get; set; }
    /// <summary>
    /// Shows a fixed VB6/Excel-style row-header handle that lets users drag
    /// rows to a new position. Defaults off so existing grids keep their
    /// current layout and behavior unless they opt in.
    /// </summary>
    [Parameter] public bool AllowRowReorder { get; set; }
    [Parameter] public Func<TValue, bool>? RowReorderPredicate { get; set; }
    /// <summary>
    /// Shows a narrow VB6-style row-selector handle column. The handle is
    /// grid chrome, not a data column, and is off by default.
    /// </summary>
    [Parameter] public bool ShowRowSelectorHandle { get; set; }
    [Parameter] public GridRowSelectorHandleShape RowSelectorHandleShape { get; set; } = GridRowSelectorHandleShape.HalfButton;
    [Parameter] public int RowSelectorHandleWidth { get; set; } = 18;
    [Parameter] public Func<TValue, bool>? RowSelectorHandlePredicate { get; set; }
    [Parameter] public Func<TValue, bool>? RowSelectorHandleEmphasisPredicate { get; set; }
    [Parameter] public double MinRowHeight { get; set; } = 16;
    [Parameter] public Func<TValue, int, double?>? RowHeightSelector { get; set; }
    [Parameter] public Func<TValue, int, string?>? RowCssClassSelector { get; set; }
    /// <summary>Optional row style selector used when exporting rows to Excel/HTML.</summary>
    [Parameter] public Func<TValue, int, GridExportCellStyle?>? RowExportStyleSelector { get; set; }
    /// <summary>Optional cell style selector used when exporting cells to Excel/HTML.</summary>
    [Parameter] public Func<TValue, string, int, GridExportCellStyle?>? CellExportStyleSelector { get; set; }
    /// <summary>Optional row hover tooltip: the returned text becomes the data row's
    /// <c>title</c>, so it shows wherever the pointer is on that row (a cell with its own
    /// title, e.g. <see cref="ClipMode.EllipsisWithTooltip"/>, keeps its own). Null or empty
    /// = no row tooltip. Arguments match <see cref="RowCssClassSelector"/>.</summary>
    [Parameter] public Func<TValue, int, string?>? RowTooltipSelector { get; set; }

    // Feature flags
    /// <summary>
    /// Per-row/per-cell editability predicate: (item, field) => can edit. VB6
    /// BeforeEdit parity — evaluated IN ADDITION to column-level AllowEditing at
    /// every edit start, every mass-edit fan-out target, the checkbox toggle,
    /// fill-down, the cell context-menu writes, and the fx-cell-editable render
    /// cue. Must be synchronous and O(1) (it runs per rendered cell). Null (the
    /// default) changes nothing. Blocked cells are silently skipped by fan-out
    /// (VB6 ValidateEdit re-check parity) and by Tab/Enter edit navigation.
    /// </summary>
    [Parameter] public Func<TValue, string, bool>? CellEditablePredicate { get; set; }

    /// <summary>Optional cell-mode selection gate, shared by pointer, ranges and
    /// keyboard navigation. Null preserves selection of read-only cells.</summary>
    [Parameter] public Func<TValue, string, bool>? CellSelectablePredicate { get; set; }

    // An item the caller could not resolve stays selectable, exactly as
    // IsCellEditableForItem treats a null item: on a virtualized grid
    // GetItemAtResolvedRowIndex returns default for every row outside the
    // provider window, and pruning those would silently drop a selection the
    // consumer's predicate never rejected.
    private bool IsCellSelectable(TValue? item, GridColumn? col)
        => SelectionSettingsRef?.Mode != SelectionMode.Cell || CellSelectablePredicate == null
           || item == null || col == null || CellSelectablePredicate(item, col.Field);

    // The row-selection checkbox cell is structural, not a data cell: it carries
    // no column and no field for a predicate to judge, and the keyboard cursor
    // must still be able to rest on it.
    private bool IsCellSelectable(int rowIndex, int cellIndex)
        => CellSelectablePredicate == null || SelectionSettingsRef?.Mode != SelectionMode.Cell
           || (ShowCheckboxColumn && cellIndex == RowSelectionCellIndex)
           || IsCellSelectable(GetItemAtResolvedRowIndex(rowIndex), VisibleColumns.ElementAtOrDefault(cellIndex));

    private bool IsCellEditableForItem(TValue? item, GridColumn? col)
        => col != null && !string.IsNullOrEmpty(col.Field)
           && (CellEditablePredicate == null || item == null || CellEditablePredicate(item, col.Field));

    [Parameter] public bool AllowSorting { get; set; }
    /// <summary>Allow multiple sort levels in the Sort dialog. Header clicks sort one column.</summary>
    [Parameter] public bool AllowMultiSorting { get; set; } = true;
    /// <summary>Show the Multi-sort group (Custom Sort...) in the header right-click menu. On by default
    /// whenever AllowSorting and AllowMultiSorting are; a page sets it false to leave the option out of
    /// its menu while keeping multi-column sorting.</summary>
    [Parameter] public bool ShowMultiSortMenu { get; set; } = true;
    [Parameter] public bool AllowFiltering { get; set; }
    /// <summary>
    /// When enabled, column filter popups render dual condition inputs (Condition 1 + AND/OR + Condition 2)
    /// for advanced filtering. Default is false (single condition).
    /// </summary>
    [Parameter] public bool EnableAdvancedFilterPopup { get; set; }
    /// <summary>
    /// When enabled, column filter popups include quick filters for (Blanks) and (Non-Blanks) rows.
    /// Default is false.
    /// </summary>
    [Parameter] public bool EnableBlankRowFilter { get; set; }
    [Parameter] public int PageSize { get; set; } = 50;
    [Parameter] public int[] PageSizes { get; set; } = [25, 50, 100, 200];
    [Parameter] public int PageButtonCount { get; set; } = 5;
    [Parameter] public int AutoPageRowThreshold { get; set; } = 10000;
    /// <summary>
    /// Clears transient filters when the grid receives a different data source
    /// instance. This prevents one context's filter (for example one FAssembly
    /// community) from hiding rows after the host reloads for another context.
    /// </summary>
    [Parameter] public bool ClearFiltersOnDataSourceChange { get; set; } = true;
    /// <summary>
    /// When opted in, selects/focuses the first visible data row when a selectable
    /// grid first receives rows, and after sorting changes the visible row order.
    /// </summary>
    [Parameter] public bool AutoSelectFirstRow { get; set; }
    /// <summary>
    /// Optional displayed-row index to select before the grid's first visible
    /// render. This is intended for picker dialogs that already know their
    /// current value when they open. The default is null, preserving the
    /// existing post-render selection path.
    /// </summary>
    [Parameter] public int? InitialSelectedRowIndex { get; set; }
    /// <summary>
    /// Gives the initial selection keyboard focus once its browser reveal has
    /// completed. Off by default so existing hosts retain their focus behavior.
    /// </summary>
    [Parameter] public bool FocusInitialSelection { get; set; }
    /// <summary>
    /// Controls Tab and Shift+Tab while focus is in a grid cell. The default
    /// traverses visible grid cells and wraps between rows. PageControl mode
    /// delegates both keys to an enclosing PageControl navigation graph.
    /// </summary>
    [Parameter] public GridTabNavigationMode TabNavigationMode { get; set; } = GridTabNavigationMode.WrapRows;
    /// <summary>Tab order slot for the grid host element. Null uses the natural document order.</summary>
    [Parameter] public int? HostTabIndex { get; set; }
    /// <summary>
    /// When the grid host receives keyboard focus before any cell is active,
    /// seed the first visible cell so arrows, Tab, and type-to-edit work immediately.
    /// </summary>
    [Parameter] public bool SeedActiveCellOnHostFocus { get; set; }
    /// <summary>
    /// When enabled, Tab on the final navigable cell and Shift+Tab on the first
    /// move focus to the adjacent control outside the grid. Disabled by default
    /// so existing grids retain row-wrapping behavior.
    /// </summary>
    [Parameter] public bool ExitGridOnTerminalTab { get; set; }
    /// <summary>
    /// Raises the normal selection callback for an initial seeded selection.
    /// Picker hosts normally leave this false because the value has not changed.
    /// </summary>
    [Parameter] public bool NotifyInitialSelectionChanged { get; set; }
    /// <summary>
    /// Fires after the seeded row has been rendered and its browser reveal has
    /// completed. Picker hosts can use this as a first-paint readiness gate.
    /// </summary>
    [Parameter] public EventCallback InitialSelectionReady { get; set; }

    /// <summary>
    /// Shows the clickable header filter icon that opens the filter popup.
    /// Disable this when the grid already renders explicit filter-bar inputs.
    /// </summary>
    [Parameter] public bool ShowHeaderFilterIcon { get; set; } = true;
    /// <summary>
    /// Optional glyph/text used for the clickable header filter icon. When
    /// blank, the grid renders a compact built-in filter glyph.
    /// </summary>
    [Parameter] public string HeaderFilterIcon { get; set; } = string.Empty;
    /// <summary>
    /// Shows the table header row. Defaults to true. When false, the thead element is not rendered.
    /// </summary>
    [Parameter] public bool ShowHeader { get; set; } = true;

    /// <summary>Opens the grid with its first cell as the current cell and the grid
    /// holding focus, so the first keystroke lands in the grid — the VSFlexGrid
    /// behaviour, where a grid always has a current cell. Re-applied for a few
    /// renders because rows usually arrive after the first one and other components
    /// on the page can take focus back; it stops as soon as a cell is current.</summary>
    [Parameter] public bool AutoFocusFirstCell { get; set; }

    /// <summary>VB6 VSFlexGrid feel: Enter in an open cell editor commits and
    /// walks to the NEXT editable cell (wrapping to the next row), exactly like
    /// Tab, instead of committing in place. Enter on a non-editing active cell
    /// still opens the editor (EditOnEnterKey), so the rhythm is
    /// type → Enter → type → Enter across the row.</summary>
    [Parameter] public bool EnterAdvancesToNextCell { get; set; }

    [Parameter] public bool AllowPaging { get; set; }
    /// <summary>False makes the grid cursor-only: clicks and keys move the
    /// active cell, editing and the click events still work, but no row or
    /// cell is ever selected and no selection event fires.</summary>
    [Parameter] public bool AllowSelection { get; set; } = true;
    [Parameter] public bool HighlightSelectedRows { get; set; } = true;
    /// <summary>False hides the cell cursor (VSFlexGrid FocusRect=flexFocusNone). The active cell
    /// still exists as the keyboard origin and scroll anchor; it is just not drawn, and the browser
    /// arrow-key preview is off. With AllowSelection=false, HighlightSelectedRows=false and
    /// EnableHover=false this makes a review-only grid: nothing on it ever looks selected.
    /// A host that flips it on a live grid should re-create the grid with @key.</summary>
    [Parameter] public bool ShowActiveCell { get; set; } = true;
    /// <summary>
    /// Enables spreadsheet-style row drag selection for multi-select row grids.
    /// Click selection is independent and always handled by <see cref="HandleRowClick"/>.
    /// </summary>
    [Parameter] public bool AllowRowDragSelection { get; set; } = true;
    /// <summary>Optional selected-row background color. When blank, the active theme decides.</summary>
    [Parameter] public string SelectedRowBackground { get; set; } = string.Empty;
    /// <summary>Optional selected-row foreground/text color. When blank, the active theme decides.</summary>
    [Parameter] public string SelectedRowForeground { get; set; } = string.Empty;
    /// <summary>Optional selected-row hover background. When blank, falls back to selected-row background.</summary>
    [Parameter] public string SelectedRowHoverBackground { get; set; } = string.Empty;
    /// <summary>Optional unselected-row hover background. When blank, the active theme decides.</summary>
    [Parameter] public string RowHoverBackground { get; set; } = string.Empty;
    /// <summary>
    /// When true, pressing Enter on the focused grid invokes
    /// <see cref="GridControlEvents{TValue}.OnRecordDoubleClick"/> for the
    /// current single selected row. This gives picker-style grids desktop
    /// behavior: click once to select, Enter to accept.
    /// </summary>
    [Parameter] public bool CommitSelectedRowOnEnter { get; set; }
    // Suppress the built-in "X rows selected … Clear Selection" banner
    // that appears above the grid header on multi-row selection. When
    // false, hosts can render their own selection toolbar above the
    // grid so its top edge stays at a fixed offset; otherwise the
    // banner pops in/out on first selection and the grid body shifts
    // vertically by ~32 px, which reads as visual "shaking" mid-drag.
    [Parameter] public bool ShowSelectionInfoBar { get; set; }
    /// <summary>
    /// Shows a compact logical row count at the bottom of the grid. The count
    /// represents the complete filtered result, not only the currently rendered
    /// row window or current page.
    /// </summary>
    [Parameter] public bool ShowRowCountInFooter { get; set; } = false;
    /// <summary>
    /// Field that receives multi-row type-ahead when no row-selection gesture
    /// has captured an editable target column. Kept as the compatibility
    /// fallback for hosts that explicitly want the older fixed-target behavior.
    /// </summary>
    [Parameter] public string? TypeAheadTargetField { get; set; }
    /// <summary>
    /// Optional alias for the same fallback role as <see cref="TypeAheadTargetField"/>.
    /// <see cref="TypeAheadTargetField"/> wins when both are supplied.
    /// </summary>
    [Parameter] public string? TypeAheadFallbackField { get; set; }
    /// <summary>
    /// In row-selection grids, highlights the editable target column across the
    /// selected rows so bulk edits have an obvious destination. Defaults off so
    /// existing row-select grids keep their current visual behavior.
    /// </summary>
    [Parameter] public bool ShowRowSelectionEditColumnCue { get; set; }
    /// <summary>
    /// Controls how batch-mode editable cells behave. MultiRow keeps the
    /// legacy FlexKit behavior: single-click enters edit and can fan out to
    /// multiple selected rows. SingleCell gives desktop-grid behavior:
    /// click selects a cell, double-click edits, and typed keys commit to
    /// that one cell on Enter.
    /// </summary>
    [Parameter] public GridBatchEditBehavior BatchEditBehavior { get; set; } = GridBatchEditBehavior.MultiRow;
    /// <summary>
    /// Opens an editable batch cell on a plain mouse click. Defaults off so
    /// grids that use click-to-select/type-to-replace keep that behavior.
    /// VB6-style grids can opt in when mouse click should call EditCell.
    /// </summary>
    [Parameter] public bool EditOnSingleClick { get; set; }
    /// <summary>
    /// Selects the transport used by generated TextBoxControl cell editors.
    /// </summary>
    [Parameter] public TextBoxTypingBehavior TextEditorTypingBehavior { get; set; } = TextBoxTypingBehavior.ServerBacked;
    /// <summary>
    /// Overrides <see cref="TextEditorTypingBehavior"/> for hosts that switch
    /// transport directly. Null follows <see cref="TextEditorTypingBehavior"/>.
    /// </summary>
    [Parameter] public bool? UseClientBufferedTextEditing { get; set; }

    private bool UsesClientBufferedTextEditing =>
        UseClientBufferedTextEditing ?? TextEditorTypingBehavior == TextBoxTypingBehavior.ClientBuffered;

    private TextBoxTypingBehavior ResolvedTextEditorTypingBehavior =>
        UsesClientBufferedTextEditing ? TextBoxTypingBehavior.ClientBuffered : TextBoxTypingBehavior.ServerBacked;
    /// <summary>
    /// In <see cref="GridBatchEditBehavior.SingleCell"/> mode, allow Ctrl/Cmd
    /// and Shift selection across cells in one column, then commit typed
    /// type-ahead values to all selected cells in that column.
    /// </summary>
    [Parameter] public bool AllowSingleCellColumnMassEdit { get; set; }
    [Parameter] public bool AllowGrouping { get; set; }
    [Parameter] public bool AllowResizing { get; set; }

    /// <summary>Best fit: double-clicking a column's resize grip sizes it to its
    /// content, and the header menu offers "Best Fit" / "Best Fit All Columns".
    /// Requires <see cref="AllowResizing"/> — a column with no grip has nothing to
    /// double-click, though the menu items and the public API still work.</summary>
    [Parameter] public bool AllowColumnAutoFit { get; set; } = true;

    /// <summary>Offer "Insert a column..." in the header right-click menu. On by default; a page sets it
    /// false to grey the item out and keep the Choose Columns dialog closed for that grid.</summary>
    [Parameter] public bool AllowColumnInsert { get; set; } = true;

    /// <summary>How many rows a best-fit measures, sampled around the scroll
    /// viewport rather than from the top, so one long value far off-screen cannot
    /// stretch the column.</summary>
    [Parameter] public int AutoFitSampleSize { get; set; } = 50;

    /// <summary>Opt-in: when <see cref="AutoFitSampleSize"/> also covers every row in view, a
    /// best fit measures every row's display text, including rows the grid does not render
    /// (row virtualization keeps only a window in the DOM), ranked by rendered width in the
    /// column's cell font. Default off: best fit measures the rendered rows around the
    /// viewport only.</summary>
    [Parameter] public bool AutoFitEveryRow { get; set; }

    /// <summary>Floor for a best-fit width, in px. A column's own
    /// <see cref="GridColumn.MinWidth"/> wins when it sets one.</summary>
    [Parameter] public double AutoFitMinWidth { get; set; } = 40;

    /// <summary>Ceiling for a best-fit width, in px. A column's own
    /// <see cref="GridColumn.MaxWidth"/> wins when it sets one.</summary>
    [Parameter] public double AutoFitMaxWidth { get; set; }

    /// <summary>Optional space beyond best-fit content width. Defaults to 1; column and grid maximums still apply.</summary>
    [Parameter] public double AutoFitWidthScale { get; set; } = 1;

    /// <summary>Measure real rendered text through the DOM instead of estimating from
    /// character counts. Exact, because clipped cells still report their full
    /// scrollWidth — but it needs the rows to be on screen. Falls back to the
    /// character estimate automatically whenever the measurement is unavailable.</summary>
    [Parameter] public bool AutoFitUseDomMeasurement { get; set; } = true;
    /// <summary>
    /// When true, text cell values that start with '=' are evaluated as
    /// row-scoped arithmetic formulas. Column formulas configured on
    /// <see cref="GridColumn.Formula"/> are always evaluated.
    /// </summary>
    [Parameter] public bool AllowCellFormulas { get; set; }
    [Parameter] public bool EnableHover { get; set; } = true;
    [Parameter] public bool EnableAltRow { get; set; } = true;
    [Parameter] public bool ShowSearchBar { get; set; }
    /// <summary>
    /// Enables VB6 VSFlexGrid-style read-only type search. When the focused
    /// grid receives printable keys, it searches the clicked/active column
    /// for the first row whose text starts with the typed buffer.
    /// </summary>
    [Parameter] public bool EnableTypeSearch { get; set; }
    /// <summary>
    /// Number of seconds before the type-search buffer resets. VB6 FPickList
    /// used AutoSearchDelay=3.
    /// </summary>
    [Parameter] public int TypeSearchDelaySeconds { get; set; } = 3;
    [Parameter] public GridLines GridLines { get; set; } = GridLines.Both;
    [Parameter] public List<string>? Toolbar { get; set; }

    /// <summary>
    /// Show the built-in grid toolbar for custom <see cref="Toolbar"/> items
    /// and the search bar. Defaults to <c>null</c> meaning auto-show whenever
    /// the caller supplied custom <see cref="Toolbar"/> items / <see cref="ShowSearchBar"/>.
    /// Set to <c>true</c> to force-show or <c>false</c> to force-hide.
    /// </summary>
    [Parameter] public bool? ShowGridToolbar { get; set; }

    /// <summary>
    /// Show the built-in Expand All icon button in the group drop area.
    /// Defaults to true when AllowGrouping is enabled.
    /// </summary>
    [Parameter] public bool ShowExpandAllButton { get; set; } = true;

    /// <summary>
    /// Show the built-in Collapse All icon button in the group drop area.
    /// Defaults to true when AllowGrouping is enabled.
    /// </summary>
    [Parameter] public bool ShowCollapseAllButton { get; set; } = true;

    /// <summary>
    /// Show a compact group-strip icon that toggles normal grid view versus
    /// the advanced view exposing filters, pivot, columns, and theme tools.
    /// Defaults off so grids only show the advanced surface when a host opts in.
    /// </summary>
    [Parameter] public bool ShowAdvancedViewToggleButton { get; set; }

    /// <summary>
    /// Initial advanced-view state when <see cref="ShowAdvancedViewToggleButton"/>
    /// is enabled. Defaults to false so opt-in grids still start in normal view
    /// unless the host explicitly asks for the advanced tools to be visible.
    /// </summary>
    [Parameter] public bool DefaultAdvancedView { get; set; }

    // Resolved visibility. The advanced toggle lives in the group drop area so
    // enabling it does not create a separate toolbar row above the grid.
    internal bool ShouldRenderToolbar =>
        ShowGridToolbar ?? ((Toolbar is { Count: > 0 }) || ShowSearchBar || GridToolBarTemplate != null);

    /// <summary>Initial group columns (field names).</summary>
    [Parameter] public List<string>? GroupColumns { get; set; }

    /// <summary>
    /// Optional group header display resolver. The raw key remains unchanged for
    /// grouping/collapse state; this only changes the text painted in the group
    /// header row.
    /// </summary>
    [Parameter] public Func<string, string, IReadOnlyList<TValue>, string>? GroupHeaderTextSelector { get; set; }

    /// <summary>
    /// When true, a right-click on a group header row makes that group header current, as a
    /// left click does, before the context-menu event reaches the host, which can then read
    /// <see cref="GetCurrentGroup"/>. Off by default: a right-click on a group header changes
    /// nothing.
    /// </summary>
    [Parameter] public bool FocusGroupHeaderOnContextMenu { get; set; }

    /// <summary>Aggregate row definitions for group footers and grid footer.</summary>
    [Parameter] public List<AggregateRow>? AggregateRows { get; set; }

    /// <summary>Show an Expand All / Collapse All toggle button in the group drop area.</summary>
    [Parameter] public bool ShowGroupExpandCollapse { get; set; } = true;

    /// <summary>Show the expression-filter search button in the group drop area.</summary>
    [Parameter] public bool ShowExpressionFilterButton { get; set; }

    /// <summary>Show the grid option rail for columns, pivot, and theme actions.</summary>
    [Parameter] public bool ShowGridOptionsRail { get; set; }

    /// <summary>Show the column-options button on the grid option rail.</summary>
    [Parameter] public bool ShowColumnOptionsButton { get; set; }

    /// <summary>
    /// Deprecated. Column filtering now lives in each column header popup, so
    /// the standalone filter-panel rail button is ignored.
    /// </summary>
    [Parameter] public bool ShowFilterPanelButton { get; set; }

    /// <summary>Allow this grid to switch into the embedded pivot view.</summary>
    [Parameter] public bool AllowPivoting { get; set; }

    /// <summary>Show the pivot-mode button on the grid option rail.</summary>
    [Parameter] public bool ShowPivotPanelButton { get; set; }

    /// <summary>Show the local dark/light theme toggle on the grid option rail.</summary>
    [Parameter] public bool ShowGridThemeToggle { get; set; }
    /// <summary>
    /// Initial grid look. Most themes set colors; <see cref="GridTheme.Modern"/> also sets
    /// font, spacing and icons and is a light look. Users can change it at runtime from the
    /// Theme panel when <see cref="ShowGridThemeToggle"/> is enabled.
    /// </summary>
    [Parameter] public GridTheme Theme { get; set; } = GridTheme.Default;

    /// <summary>Show the back-to-grid button on the grid option rail.</summary>
    [Parameter] public bool ShowGridBackButton { get; set; }

    /// <summary>When true, columns currently used for grouping are hidden from the data grid.</summary>
    [Parameter] public bool HideGroupedColumns { get; set; } = true;

    /// <summary>When true, the user can drag a column header onto another to
    /// reorder columns. Default true. (Drag-to-group is always wired separately
    /// through the group drop area when <see cref="AllowGrouping"/> is on.)</summary>
    [Parameter] public bool AllowColumnReorder { get; set; } = true;

    /// <summary>
    /// Enables the built-in right-click column header menu. Hosts that need a
    /// legacy text-edit context menu can turn this off and handle the bubbled
    /// contextmenu event themselves.
    /// </summary>
    [Parameter] public bool EnableHeaderContextMenu { get; set; } = true;

    /// <summary>
    /// When true, the header context menu renders a compact checked column
    /// list instead of the standard group/hide/rename/print command set.
    /// </summary>
    [Parameter] public bool HeaderContextMenuShowsColumns { get; set; }

    /// <summary>
    /// Opt-in: left-clicking a header opens the checked column list instead of
    /// sorting. Right-click also uses that list. Requires the header menu to be enabled.
    /// </summary>
    [Parameter] public bool HeaderClickShowsColumns { get; set; }

    /// <summary>
    /// Optional host action exposed as Attachments in the standard column-header
    /// menu. The selected column field is supplied so hosts can retain context.
    /// The menu item is hidden when no handler is registered.
    /// </summary>
    [Parameter] public EventCallback<string> OnHeaderAttachmentsRequested { get; set; }

    /// <summary>
    /// Enables a lightweight Cut/Copy/Paste/Delete menu on data cells. Off by
    /// default so existing grids keep their current right-click behavior.
    /// </summary>
    [Parameter] public bool EnableCellContextMenu { get; set; }

    /// <summary>
    /// A right-click on a data cell or a group header row opens the column menu for that
    /// column, as a right-click on its header does. Off by default.
    /// </summary>
    [Parameter] public bool ColumnMenuOnCells { get; set; }

    /// <summary>
    /// Color used for the vertical column-reorder insertion pipe. Defaults to a
    /// dark grey-black (the theme's blue under <see cref="GridTheme.Modern"/>); callers
    /// can set any valid CSS color.
    /// </summary>
    [Parameter] public string ColumnReorderPipeColor { get; set; } = "#2b2b2b";

    /// <summary>
    /// When true, the header-menu Print command opens the small print-options
    /// dialog. When false, Print immediately exports a PDF with the configured
    /// default print options.
    /// </summary>
    [Parameter] public bool ShowPrintOptionsDialog { get; set; } = true;

    /// <summary>Default orientation for GridControl PDF print/export.</summary>
    [Parameter] public GridPdfOrientation DefaultPrintOrientation { get; set; } = GridPdfOrientation.Portrait;

    /// <summary>Default page size for GridControl PDF print/export.</summary>
    [Parameter] public GridPdfPageSize DefaultPrintPageSize { get; set; } = GridPdfPageSize.Letter;

    /// <summary>Default column layout for GridControl PDF print/export.</summary>
    [Parameter] public GridPdfColumnLayout DefaultPrintColumnLayout { get; set; } = GridPdfColumnLayout.WrapText;

    /// <summary>Default gridline visibility for GridControl PDF print/export.</summary>
    [Parameter] public bool DefaultPrintGridLines { get; set; } = true;

    /// <summary>Default zoom mode for GridControl PDF print/export.</summary>
    [Parameter] public GridPdfZoomMode DefaultPrintZoomMode { get; set; } = GridPdfZoomMode.FitToPage;

    /// <summary>Default zoom percentage used when <see cref="DefaultPrintZoomMode"/> is Percent.</summary>
    [Parameter] public int DefaultPrintZoomPercent { get; set; } = 100;

    /// <summary>
    /// Include grid footer aggregate rows in Print and Save As exports when
    /// the grid declares AggregateRows with ShowInFooter=true.
    /// </summary>
    [Parameter] public bool IncludeTotalsInExport { get; set; } = true;

    /// <summary>Optional schema for the Choose Columns dialog. Hosts that
    /// have a saved layout with columns the grid isn't currently rendering
    /// (e.g. legacy "Hidden=true" entries) pass them here so the dialog can
    /// list them with unchecked boxes. When null the dialog falls back to the
    /// rendered <c>&lt;GridColumn&gt;</c> children.</summary>
    [Parameter] public IEnumerable<ChooseColumnDescriptor>? AvailableColumns { get; set; }

    /// <summary>Optional "factory default" layout for the Choose Columns dialog's
    /// <em>Restore Default Layout</em> button. When supplied, clicking that button
    /// resets each listed column's checked state and order to match this schema
    /// (columns absent from it keep their current state). When null, Restore
    /// Default falls back to the in-memory snapshot taken when the dialog first
    /// opened. The grid is general-purpose: it neither knows nor cares where the
    /// host sourced these from (a service, a config, hardcoded) — it just applies
    /// them. Hosts populate this exactly like <see cref="AvailableColumns"/>.</summary>
    [Parameter] public IEnumerable<ChooseColumnDescriptor>? DefaultColumns { get; set; }

    /// <summary>Fires when the user clicks OK in the Choose Columns dialog.
    /// When subscribed, the host is fully responsible for applying the new
    /// visibility/order to its layout system (and re-rendering the grid).
    /// When NOT subscribed, the grid falls back to its built-in behaviour:
    /// applies visibility overrides locally and reorders the underlying
    /// <c>GridColumnsBase._columns</c> list.</summary>
    [Parameter] public EventCallback<ChooseColumnsResult> OnColumnsChosen { get; set; }

    /// <summary>Fires whenever the user mutates a persistable aspect of the
    /// grid (column reorder, resize, group/ungroup, hide via header menu,
    /// rename via header menu). The argument is a snapshot of the grid's
    /// current state — column order, visibility, widths, header overrides,
    /// group columns. Hosts that own their layout via a service like
    /// <c>GridLayoutService</c> subscribe to this and persist on each event.
    ///
    /// <para>Distinct from <see cref="OnColumnsChosen"/>, which is specific
    /// to the Choose Columns dialog. <c>OnLayoutChanged</c> covers all
    /// other user mutations.</para></summary>
    [Parameter] public EventCallback<GridSettings> OnLayoutChanged { get; set; }

    /// <summary>Opt-in persistence key for this grid's user-modifiable state
    /// (column order, visibility, widths, header renames, group columns).
    /// When non-empty AND an <see cref="IGridSettingsStore"/> is registered
    /// in DI, the grid auto-loads on first render and auto-saves on every
    /// user manipulation.
    ///
    /// <para>Format: <c>{FormName}.{gridName}</c> with optional
    /// <c>.{instanceKey}</c> suffix — same convention as a host's own
    /// grid-layout table. Examples: <c>"FOrders.gItems"</c>,
    /// <c>"FOrders.gItems.(0)"</c>.</para></summary>
    [Parameter] public string? PersistenceKey { get; set; }

    // Resolved lazily from the service provider so the grid still works in
    // apps that haven't registered an IGridSettingsStore. A direct
    // `[Inject] IGridSettingsStore?` would force every consumer to register
    // one, throwing InvalidOperationException at render time when missing —
    // which is exactly the bug we hit after disabling the cache layer.
    [Inject] private IServiceProvider Services { get; set; } = default!;
    private IGridSettingsStore? GridSettingsStore =>
        Services?.GetService(typeof(IGridSettingsStore)) as IGridSettingsStore;

    /// <summary>True after the persisted settings (if any) have been loaded
    /// and applied for the current <see cref="PersistenceKey"/>. Suppressed
    /// to prevent firing a save during the initial apply.</summary>
    private bool _gridSettingsLoaded;
    private string? _gridSettingsLoadedKey;
    /// <summary>The most-recently loaded-or-saved settings. Re-applied to
    /// new column instances when the host rebuilds the grid mid-session
    /// (e.g. FAssembly bumping ItemsGridLayoutVersion after a Pricing
    /// Community change reloads the column dict from the database).</summary>
    private GridSettings? _lastAppliedSettings;
    /// <summary>Hash of the live column-Field sequence at the moment we last
    /// applied <see cref="_lastAppliedSettings"/>. When the actual sequence
    /// drifts from this — only happens when the host swaps in a new column
    /// list — we re-run the apply so the user's saved order/widths land on
    /// the new instances.</summary>
    private string? _lastAppliedColumnSignature;

    /// <summary>Show item count on group header rows.</summary>
    [Parameter] public bool ShowGroupCount { get; set; }

    // ── Chart View ────────────────────────────────────────────────────────
    // When ShowAsChart is true the grid replaces its normal table rendering
    // with a stack of mini bar-charts, one per data row. Each row's
    // ChartValueFields property values become its bars; ChartLabelField is
    // the row's label. The rest of the grid (toolbar, grouping bar, etc.)
    // stays untouched so consumers can still toggle sort / search / save.

    /// <summary>When true, render data rows as bar charts instead of a table.</summary>
    [Parameter] public bool ShowAsChart { get; set; }

    /// <summary>Property names whose numeric values become bars (one bar per field) in chart mode.</summary>
    [Parameter] public IList<string>? ChartValueFields { get; set; }

    /// <summary>Property name to use as each row's chart label. Falls back to the first visible column's field.</summary>
    [Parameter] public string? ChartLabelField { get; set; }

    /// <summary>Optional human-readable axis labels for each value field.</summary>
    [Parameter] public IList<string>? ChartValueLabels { get; set; }

    /// <summary>Bar color in chart mode. Defaults to brand blue.</summary>
    [Parameter] public string ChartBarColor { get; set; } = "#2563eb";

    /// <summary>Show numeric values above each bar in chart mode.</summary>
    [Parameter] public bool ChartShowValues { get; set; } = false;

    /// <summary>
    /// When true, all groups start collapsed on first render. Default is
    /// <c>false</c> — groups start expanded so the user immediately sees the
    /// detail rows under each grouping. Callers that prefer the collapsed-on-
    /// load summary view can set this to <c>true</c>.
    /// </summary>
    [Parameter] public bool DefaultGroupsCollapsed { get; set; } = false;

    /// <summary>
    /// Optional color applied to the *values* of the grouped column (the
    /// group-header row text and the chips in the grouping bar). Default is
    /// empty — the toolkit applies no color, so the value inherits whatever
    /// the surrounding row text uses. Consumers wire their brand color
    /// explicitly (FlexCore is a toolbox; brand colors are app concerns).
    /// </summary>
    [Parameter] public string GroupedColumnColor { get; set; } = "";

    /// <summary>
    /// Optional text color for the grouped value displayed on group-header
    /// rows. When empty, falls back to <see cref="GroupedColumnColor"/> for
    /// backward compatibility.
    /// </summary>
    [Parameter] public string GroupItemTextColor { get; set; } = "";

    /// <summary>
    /// Optional text color for aggregate totals rendered for a group: inline
    /// group-header totals, group-caption totals, and group-footer totals.
    /// Empty means the toolkit's default aggregate colors are used.
    /// </summary>
    [Parameter] public string GroupTotalTextColor { get; set; } = "";

    /// <summary>
    /// Built-in preset for the group expand/collapse indicator on group-header
    /// rows. Pick one of <see cref="GroupExpandIconStyle.PlusMinus"/> or
    /// <see cref="GroupExpandIconStyle.Triangle"/>. To go beyond the presets,
    /// use the <see cref="ExpandIconTemplate"/> / glyph / style parameters
    /// below — those override this preset.
    /// </summary>
    [Parameter] public GroupExpandIconStyle GroupExpandIconStyle { get; set; } = GroupExpandIconStyle.PlusMinus;

    // ── Caller-supplied glyph/icon overrides ─────────────────────────────
    // These let consumers swap in any glyph or markup without changing the
    // toolkit. Resolution order (highest to lowest):
    //   1. ExpandIconTemplate    — full RenderFragment(bool isExpanded)
    //   2. CollapsedGlyph / ExpandedGlyph + ExpandIconStyle (string knobs)
    //   3. GroupExpandIconStyle preset (built-in default)

    /// <summary>
    /// Glyph rendered when a group is collapsed. Null falls back to the
    /// <see cref="GroupExpandIconStyle"/> preset ("+" or "▶").
    /// </summary>
    [Parameter] public string? CollapsedGlyph { get; set; }

    /// <summary>
    /// Glyph rendered when a group is expanded. Null falls back to the
    /// <see cref="GroupExpandIconStyle"/> preset ("−" or "▼").
    /// </summary>
    [Parameter] public string? ExpandedGlyph { get; set; }

    /// <summary>
    /// Inline CSS style applied to the expand/collapse glyph span. Null falls
    /// back to a sensible toolkit default for the chosen
    /// <see cref="GroupExpandIconStyle"/>.
    /// </summary>
    [Parameter] public string? ExpandIconStyle { get; set; }

    /// <summary>
    /// Optional RenderFragment that completely overrides the expand/collapse
    /// icon. Receives a bool indicating whether the group is currently
    /// expanded (true) or collapsed (false). The fragment is responsible for
    /// its own markup and click handling — typical use: render an &lt;i&gt;
    /// font-icon, an &lt;img&gt;, or any custom glyph.
    /// </summary>
    [Parameter] public RenderFragment<bool>? ExpandIconTemplate { get; set; }

    // Resolved values used by RenderGroupedRows.
    internal string ResolveCollapsedGlyph() =>
        CollapsedGlyph ?? (GroupExpandIconStyle == GroupExpandIconStyle.PlusMinus ? "+" : "▶");

    internal string ResolveExpandedGlyph() =>
        ExpandedGlyph ?? (GroupExpandIconStyle == GroupExpandIconStyle.PlusMinus ? "−" : "▼");

    internal string? ResolveExpandIconStyle() =>
        ExpandIconStyle ?? (GroupExpandIconStyle == GroupExpandIconStyle.PlusMinus
            ? FxGridIconStyles.PlusMinus
            : null);   // Triangle → no inline style; CSS class drives it

    // True while the group toggle shows a preset glyph with its preset style.
    private bool UsesBuiltInGroupExpandIcon =>
        CollapsedGlyph == null && ExpandedGlyph == null && ExpandIconStyle == null;

    private string ResolvedGroupItemTextColor =>
        !string.IsNullOrWhiteSpace(GroupItemTextColor)
            ? GroupItemTextColor.Trim()
            : (string.IsNullOrWhiteSpace(GroupedColumnColor) ? "" : GroupedColumnColor.Trim());

    private string ResolvedGroupTotalTextColor =>
        string.IsNullOrWhiteSpace(GroupTotalTextColor) ? "" : GroupTotalTextColor.Trim();

    // A lighter tint of the resolved group item color used for the chip background.
    // Uses color-mix() so any caller-supplied colour produces a sensible soft
    // tint without needing colour-space math in C#.
    private string GroupedColumnColorSoft => $"color-mix(in srgb, {ResolvedGroupItemTextColor} 12%, white)";
    // The Modern theme draws the pipe in its blue unless the app picks another color; the
    // default value itself cannot be told apart from an unset one, so it gives way too.
    private string ResolvedColumnReorderPipeColor
    {
        get
        {
            var color = string.IsNullOrWhiteSpace(ColumnReorderPipeColor) ? "#2b2b2b" : ColumnReorderPipeColor.Trim();
            return _activeGridTheme == GridTheme.Modern && string.Equals(color, "#2b2b2b", StringComparison.OrdinalIgnoreCase)
                ? "#2563eb"
                : color;
        }
    }

    private string? GroupItemTextStyle =>
        string.IsNullOrEmpty(ResolvedGroupItemTextColor) ? null : $"color:{ResolvedGroupItemTextColor};";

    private string? GroupTotalTextStyle =>
        string.IsNullOrEmpty(ResolvedGroupTotalTextColor) ? null : $"color:{ResolvedGroupTotalTextColor};";

    private bool SingleCellColumnMassEditEnabled =>
        BatchEditBehavior == GridBatchEditBehavior.SingleCell && AllowSingleCellColumnMassEdit;

    private string GridContentStyle
    {
        get
        {
            if (string.IsNullOrEmpty(Height))
                return string.Empty;

            if (!ScrollTrack && (UseRowWindowing || UseGroupedRowWindowing))
                return "overflow-x:auto; overflow-y:hidden; flex:1;";

            // A paged grid scrolls too: a page taller than the box (a 200-value batch in a
            // short list) would otherwise clip its lower rows, with no scrollbar or wheel.
            return "overflow:auto; flex:1;";
        }
    }

    private string? GetRowTooltip(TValue item, int rowIndex)
    {
        if (RowTooltipSelector == null)
            return null;

        try
        {
            var tooltip = RowTooltipSelector.Invoke(item, rowIndex);
            return string.IsNullOrEmpty(tooltip) ? null : tooltip;
        }
        catch
        {
            return null;
        }
    }

    private string GetRowCssClass(TValue item, int rowIndex)
    {
        if (RowCssClassSelector == null)
            return string.Empty;

        try
        {
            return RowCssClassSelector.Invoke(item, rowIndex) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    // Inline style for the host div. Only emits the GroupedColumnColor CSS
    // variables when the caller actually supplied a color — empty-string
    // assignments (e.g. "--fx-grid-group-color: ;") suppress the var() fallback
    // in the stylesheet, leaving the chip background unset and invisible.
    private string HostStyle
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("--fx-grid-reorder-pipe-color:").Append(ResolvedColumnReorderPipeColor).Append("; ");
            if (!string.IsNullOrWhiteSpace(SelectedRowBackground))
                sb.Append("--fx-grid-selected-row-bg:").Append(SelectedRowBackground).Append("; ");
            if (!string.IsNullOrWhiteSpace(SelectedRowForeground))
                sb.Append("--fx-grid-selected-row-color:").Append(SelectedRowForeground).Append("; ");
            if (!string.IsNullOrWhiteSpace(SelectedRowHoverBackground))
                sb.Append("--fx-grid-selected-row-hover-bg:").Append(SelectedRowHoverBackground).Append("; ");
            if (!string.IsNullOrWhiteSpace(RowHoverBackground))
                sb.Append("--fx-grid-row-hover-bg:").Append(RowHoverBackground).Append("; ");
            if (!string.IsNullOrEmpty(ResolvedGroupItemTextColor))
            {
                sb.Append("--fx-grid-group-color:").Append(ResolvedGroupItemTextColor).Append("; ");
                sb.Append("--fx-grid-group-color-soft:").Append(GroupedColumnColorSoft).Append("; ");
                sb.Append("--fx-grid-group-item-text-color:").Append(ResolvedGroupItemTextColor).Append("; ");
            }
            if (!string.IsNullOrEmpty(ResolvedGroupTotalTextColor))
            {
                sb.Append("--fx-grid-group-total-text-color:").Append(ResolvedGroupTotalTextColor).Append("; ");
            }
            sb.Append("box-sizing:border-box; min-width:0; min-height:0; max-width:100%; max-height:100%; ");
            var height = ResolveViewportSafeSize(Height, ViewportSafeMaxHeight);
            var width = ResolveViewportSafeSize(Width, ViewportSafeMaxWidth);
            if (!string.IsNullOrEmpty(height))
            {
                sb.Append("height:").Append(height).Append("; ");
                if (IsPercentageOnlySize(height))
                    sb.Append("flex:1 1 0; ");
            }
            if (!string.IsNullOrEmpty(width))  sb.Append("width:").Append(width).Append("; ");
            return sb.ToString();
        }
    }

    private bool GridContextMenuPreventDefault => EnableCellContextMenu || ColumnMenuOnCells || PreventDefaultContextMenu || OnContextMenu.HasDelegate;

    private async Task HandleGridContextMenu(MouseEventArgs e)
    {
        if (OnContextMenu.HasDelegate)
            await OnContextMenu.InvokeAsync(e);
    }

    private string? ResolveViewportSafeSize(string? size, string maxSize)
    {
        if (string.IsNullOrWhiteSpace(size))
            return null;

        var trimmed = size.Trim();
        if (!EnableViewportSafeSizing || string.IsNullOrWhiteSpace(maxSize))
            return trimmed;

        // Percentage-only sizes fill the parent. The CSS min-width/min-height
        // reset above lets the parent shrink instead of forcing page scroll.
        if (IsPercentageOnlySize(trimmed))
            return trimmed;

        if (TryParsePixelSize(trimmed, out var sizePx) &&
            TryParsePixelSize(maxSize, out var maxPx) &&
            sizePx <= maxPx)
        {
            return trimmed;
        }

        if (TryParsePixelSize(trimmed, out _) || IsViewportOrCalculatedSize(trimmed))
            return $"min({trimmed}, {maxSize})";

        return trimmed;
    }

    private static bool IsPercentageOnlySize(string value)
    {
        return value.EndsWith("%", StringComparison.Ordinal) &&
               !value.Contains("calc", StringComparison.OrdinalIgnoreCase) &&
               !value.Contains("vh", StringComparison.OrdinalIgnoreCase) &&
               !value.Contains("vw", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsViewportOrCalculatedSize(string value)
    {
        return value.Contains("calc", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("vh", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("vw", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParsePixelSize(string value, out double pixels)
    {
        pixels = 0;
        if (!value.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            return false;

        return double.TryParse(
            value[..^2].Trim(),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out pixels);
    }

    private static string CombineStyles(params string?[] styles)
    {
        var normalized = styles
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim().TrimEnd(';'))
            .Where(s => s.Length > 0);

        return string.Join(";", normalized);
    }

    private string GetRowStyle(TValue item, int rowIndex, bool isSelected)
    {
        var sb = new StringBuilder();
        if (isSelected && HighlightSelectedRows)
            sb.Append("background:var(--fx-grid-selected-row-bg,#b6c8dd);");

        var height = GetEffectiveRowHeight(item, rowIndex);
        if (height.HasValue)
            sb.Append("height:")
              .Append(height.Value.ToString("0.##", CultureInfo.InvariantCulture))
              .Append("px;");

        return sb.ToString();
    }

    private bool IsCellSelectionRow(TValue item, int rowIndex)
    {
        // Not gated on SelectionMode.Cell: a Row-mode grid whose columns set
        // AllowCellDragSelection really does fill _selectedCells (batch edit fans
        // out across them), and requiring Cell mode left those rows with no
        // selection paint at all while the selection itself was live.
        if (_selectedCells.Count == 0)
            return false;

        var resolvedRowIndex = ResolveRowIndex(item, rowIndex);
        if (UseBlazorServerOptimization && _renderPassActive)
            return IsCellSelectionRowFromOptimizedRenderSet(resolvedRowIndex);

        return _selectedCells.Any(cell => cell.RowIndex == resolvedRowIndex);
    }

    private double? GetEffectiveRowHeight(TValue item, int rowIndex)
    {
        var resolvedRowIndex = ResolveRowIndex(item, rowIndex);
        if (_runtimeRowHeights.TryGetValue(resolvedRowIndex, out var runtimeHeight))
            return Math.Max(MinRowHeight, runtimeHeight);

        var selectedHeight = RowHeightSelector?.Invoke(item, resolvedRowIndex);
        if (selectedHeight.HasValue && selectedHeight.Value > 0)
            return Math.Max(MinRowHeight, selectedHeight.Value);

        return RowHeight > 0 ? Math.Max(MinRowHeight, RowHeight) : null;
    }

    // Track whether we've already applied DefaultGroupsCollapsed so it only
    // fires once (first render) — after that the user controls collapse state.
    private bool _appliedDefaultCollapsed;

    // Child settings components
    [Parameter] public FilterSettings? FilterSettingsRef { get; set; }
    [Parameter] public PageSettings? PageSettingsRef { get; set; }
    [Parameter] public EditSettings? EditSettingsRef { get; set; }
    [Parameter] public SelectionSettings? SelectionSettingsRef { get; set; }
    [Parameter] public GridControlEvents<TValue>? EventsRef { get; set; }

    // Direct event callbacks (shorthand without EventsRef)
    [Parameter] public EventCallback<string> OnToolbarItemClick { get; set; }
    [Parameter] public EventCallback<RowResizeEventArgs<TValue>> RowResizing { get; set; }
    [Parameter] public EventCallback<RowResizeEventArgs<TValue>> RowResized { get; set; }
    [Parameter] public EventCallback<RowReorderEventArgs<TValue>> RowReordering { get; set; }
    [Parameter] public EventCallback<RowReorderEventArgs<TValue>> RowReordered { get; set; }
    /// <summary>Factory used to create a new row item when adding rows.</summary>
    [Parameter] public Func<TValue>? NewItemFactory { get; set; }
    /// <summary>When enabled, keeps one real blank new row at the end of the grid.</summary>
    [Parameter] public bool EnsureTrailingNewRow { get; set; }
    /// <summary>Optional predicate that tells the grid whether its tracked trailing new row is still blank.</summary>
    [Parameter] public Func<TValue, bool>? IsTrailingNewRow { get; set; }
    /// <summary>Show the tracked trailing new row with no cell text while it is still blank (<see cref="IsTrailingNewRow"/>,
    /// which this option requires), whatever defaults <see cref="NewItemFactory"/> gave it, as a legacy grid's empty append
    /// row looks; a number cell's editor there also opens empty. Other rows keep their text, zeros included. Opt-in.</summary>
    [Parameter] public bool BlankTrailingNewRowText { get; set; }

    private bool ShowsBlankTrailingNewRow(TValue row)
        => BlankTrailingNewRowText && IsTrailingNewRow != null && IsPinnedTrailingNewRow(row);
    /// <summary>When enabled, moving forward from the last cell appends a new row and focuses its first editable cell.</summary>
    [Parameter] public bool AddNewRowOnLastCellExit { get; set; }
    /// <summary>Optional guard for <see cref="AddNewRowOnLastCellExit"/>; return false to leave focus at the grid edge.</summary>
    [Parameter] public Func<TValue, bool>? CanAddNewRowOnLastCellExit { get; set; }
    /// <summary>Factory used to clone an existing row before editing.</summary>
    [Parameter] public Func<TValue, TValue>? CloneFactory { get; set; }

    // ── Internal State ───────────────────────────────────────────────────

    internal GridColumnsBase? _columnsContainer;
    // Column fields are identifiers throughout the grid (property lookup,
    // filters, provider descriptors and layout state all treat them without
    // regard to casing). Keep sort/filter state on the same contract so an
    // imperative call using "name" cannot create a second state beside a
    // declarative column whose field is "Name".
    private readonly Dictionary<string, ColumnState> _columnStates =
        new(StringComparer.OrdinalIgnoreCase);
    // Sort priority follows the user's sort interaction order. ColumnState's
    // insertion order is unrelated because filtering can create it first.
    private readonly List<string> _sortPriorityFields = new();
    private readonly PageState _pageState = new();
    private HashSet<TValue>? _selectedItemsSet;
    private HashSet<TValue> _selectedItems =>
        _selectedItemsSet ??= new HashSet<TValue>(new GridItemIdentityComparer(this));
    private readonly HashSet<(int RowIndex, int CellIndex)> _selectedCells = new();
    private (int RowIndex, int CellIndex)? _activeCell;
    private readonly string _accessibleGridDomId = $"fx-grid-{Guid.NewGuid():N}";

    private string? GridActiveDescendantId =>
        RowTemplate is null
        && _activeCell is { RowIndex: >= 0 } active
        && (active.CellIndex >= 0 || (ShowCheckboxColumn && active.CellIndex == RowSelectionCellIndex))
            ? GetGridCellDomId(active.RowIndex, active.CellIndex)
            : null;

    private string GetGridCellDomId(int rowIndex, int cellIndex) =>
        $"{_accessibleGridDomId}-r{rowIndex}-c{cellIndex}";

    /// <summary>
    /// Provider DTO instances are commonly recreated after a range leaves the
    /// cache. When an ItemKeySelector is supplied, selection/expansion identity
    /// follows that stable key instead of reference equality. Local DataSource
    /// behavior remains exactly the TValue equality contract it used before.
    /// </summary>
    private sealed class GridItemIdentityComparer(GridControl<TValue> owner) : IEqualityComparer<TValue>
    {
        public bool Equals(TValue? left, TValue? right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left is null || right is null)
                return false;

            if (owner.TryGetProviderIdentityKey(left, out var leftKey)
                && owner.TryGetProviderIdentityKey(right, out var rightKey))
            {
                return EqualityComparer<object>.Default.Equals(leftKey, rightKey);
            }

            return EqualityComparer<TValue>.Default.Equals(left, right);
        }

        public int GetHashCode(TValue item)
        {
            if (item is not null && owner.TryGetProviderIdentityKey(item, out var key))
                return key.GetHashCode();
            return item is null ? 0 : EqualityComparer<TValue>.Default.GetHashCode(item);
        }
    }

    private bool TryGetProviderIdentityKey(TValue item, out object key)
    {
        key = null!;
        if (!UsesItemsProvider || ItemKeySelector is null)
            return false;

        try
        {
            var candidate = ItemKeySelector(item);
            if (candidate is null)
                return false;
            key = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool _headerPointerFocusPending;
    // Column of the last header click or drag, until the next key, row/cell click or
    // seed. While it is set and the grid has no cursor, focus does not plant one (the
    // reveal would scroll back to column 0); the first navigation key seeds there.
    private string? _headerSeedField;
    private EventCallback<MouseEventArgs>? _nonRenderingHeaderMouseDown;
    private EventCallback<MouseEventArgs> NonRenderingHeaderMouseDown =>
        _nonRenderingHeaderMouseDown ??= NonRenderingEventHandler.Create<MouseEventArgs>(HandleHeaderMouseDown);

    private void HandleHeaderMouseDown(MouseEventArgs _) => _headerPointerFocusPending = true;

    private async Task HandleHostFocusSeed(FocusEventArgs _)
    {
        // A header press can focus the scroll host before its click sorts. It must
        // not seed/reveal the first cell and pull a scrolled header out of view.
        if (_headerPointerFocusPending)
        {
            _headerPointerFocusPending = false;
            return;
        }
        if (!SeedActiveCellOnHostFocus && PageNavigationContext?.HandlesTabNavigation != true)
            return;

        var pageEntry = false;
        if (PageNavigationContext?.HandlesTabNavigation == true)
        {
            try
            {
                _gridJsModule ??= await ImportGridJsModuleAsync();
                pageEntry = await _gridJsModule.InvokeAsync<bool>("takePageNavigationEntry", _gridFocusElement);
            }
            catch (JSException) { }
            catch (InvalidOperationException) { }
        }
        if (_activeCell != null)
            _headerSeedField = null;
        if (!pageEntry && (!SeedActiveCellOnHostFocus || _activeCell != null))
            return;
        // A header click left the grid without a cursor: a later focus-in (window
        // re-activation, programmatic refocus) must not plant and reveal one either.
        // The first navigation key seeds it on that header's column.
        if (!pageEntry && _headerSeedField != null)
            return;

        var firstRow = pageEntry
            ? GetKeyboardNavigationRowItems().FirstOrDefault()
            : GetFirstKeyboardSeedRow();
        if (firstRow == null)
            return;

        var firstColumn = VisibleColumns.FirstOrDefault(IsKeyboardNavigationTargetColumn);
        if (firstColumn == null)
            return;

        await SelectProgrammaticCellAsync(firstRow, firstColumn.Field);
        RememberKeyboardNavigationSource(firstRow, ResolveRowIndex(firstRow, 0), ResolveVisibleColumnIndex(firstColumn.Field));
        _headerSeedField = null;
        _pendingActiveCellScrollIntoView = true;
        await InvokeAsync(StateHasChanged);
    }

    private (int RowIndex, int CellIndex)? _pointerFillCell;
    private bool _expandAllGroups;
    private bool _allGroupsCollapsed;
    private TValue? _trailingNewRowItem;
    private bool _hasTrailingNewRowItem;
    private bool _ensuringTrailingNewRow;
    private readonly HashSet<string> _collapsedGroupPaths = new(StringComparer.OrdinalIgnoreCase);
    private (int RowIndex, int CellIndex)? _lastSelectedCell;
    private int? _lastSelectedRowIndex;
    private bool _popupFocusClaimed;
    private bool _popupFocusHostFocused;
    private bool _popupFocusApplied;
    private bool _popupFocusTakeDomFocus;
    // One-shot: the synthetic click that Enter fires on a template popup
    // opener also bubbles to the cell, whose normal click path would pull
    // focus back to this grid after the popup already took it.
    private bool _suppressNextCellClickFromKeyActivation;
    private DateTime _suppressNextCellClickFromKeyActivationUntilUtc = DateTime.MinValue;

    // Drag-select state. Mousedown on a row in SelectionType.Multiple
    // captures the anchor; mouseenter on a different row while the left
    // button is still held extends the selection range. Mouseup ends the
    // drag immediately and marks the trailing click event (browser fires
    // mousedown->mouseup->click) to be swallowed rather than collapsing
    // back to a single-row selection.
    private int? _dragAnchorRowIndex;
    // Drag/Shift-range selection works in VISIBLE row-index space, not raw
    // DataSource indices — see GetVisibleRowItems for why. We track the
    // anchor / last-selected items themselves so the index is recomputed
    // against the current visible list each time the user extends the
    // selection (the visible list shifts whenever a group collapses).
    private TValue? _dragAnchorItem;
    private TValue? _lastSelectedItem;
    private bool _isDragSelecting;
    private bool _suppressNextClickAfterDragSelect;
    private DateTime _suppressNextClickAfterDragSelectUntilUtc = DateTime.MinValue;
    // One-shot latch: a press whose click reached HandleCellClick must not ALSO
    // run HandleRowClick. The td's onclick stopPropagation is meant to guarantee
    // that, but it is not honored on every grid (the tr click leaks through and
    // the second SelectRow pass un-toggles Ctrl / collapses Shift ranges).
    // Reset on every mousedown, consumed by the leaked row click.
    private bool _cellClickHandledForPress;
    // True while the click leg of a press runs when the pressed cell was
    // ALREADY the active cell before the press — the EditOnActiveCellClick
    // (second click edits) gesture reads it; mousedown itself moves
    // _activeCell, so the click leg cannot recompute this.
    private bool _pressWasOnAlreadyActiveCell;
    private (int RowIndex, int CellIndex)? _cellDragAnchor;
    private bool _isCellDragSelecting;

    // Editing
    private bool _isEditing;
    private int _editingRowIndex = -1;
    private TValue? _editItem;

    // Batch editing (cell-level inline editing)
    private TValue? _batchEditItem;
    private int _batchEditRowIndex = -1;
    private string? _batchEditField;
    private string? _batchEditValue;
    // Enter on a required-list validation miss flashes the refused text red
    // for ~2s (owner spec 2026-08-30, VB6 MsgBox-then-blank analog) before the
    // edit is discarded; this flag styles the editor input during the flash.
    private bool _batchEditInvalidFlash;
    // True only after the user actually mutated the input value via oninput.
    // Gates the multi-row fan-out so that auto-fired commits (Blazor blur
    // cascade, focus round-trips) at click time can't blast the cell's
    // pre-edit value across the rest of the selection.
    private bool _batchEditDirty;
    // Mouse single-click opens the editor without visibly selecting the text,
    // but the first typed character should still replace the selected cell's
    // full value. Double-click/editor-in-text starts leave this false.
    private bool _batchEditReplaceOnFirstInput;

    // Browser Tab can blur the input before Blazor Server processes the
    // keydown. Keep the just-committed cell so the Tab handler can still move
    // to the next displayed editable cell after blur has cleared live edit
    // state.
    private TValue? _lastCommittedBatchEditItem;
    private int _lastCommittedBatchEditRowIndex = -1;
    private string? _lastCommittedBatchEditField;
    private TValue? _lastKeyboardNavigationItem;
    private int _lastKeyboardNavigationRowIndex = -1;
    private int _lastKeyboardNavigationCellIndex = -1;
    private bool _hasLastKeyboardNavigationSource;
    private TValue? _keyboardRangeAnchorItem;
    private int _keyboardRangeAnchorCellIndex = -1;
    private string _typeSearchBuffer = "";
    private DateTime _typeSearchLastInputUtc = DateTime.MinValue;
    private TValue? _typeSearchMatchItem;
    private string? _typeSearchMatchField;
    private bool _hasTypeSearchMatch;
    // Owner directive 2026-08-01: clicking/sorting a column HEADER makes that
    // column the type-search target until the user clicks a cell elsewhere.
    private string? _typeSearchHeaderField;

    // Set by StartBatchEdit. Consumed by OnAfterRenderAsync after the
    // batch input exists in the DOM so a single-click edit immediately
    // accepts typing instead of leaving focus on the grid host/cell.
    private bool _pendingBatchEditFocus;

    // Set by StartBatchEdit when the column has SelectAllOnEdit=true.
    // Consumed alongside _pendingBatchEditFocus to optionally select the
    // current value. Reset immediately so later renders do not re-select
    // while the user is typing.
    private bool _pendingBatchEditSelectAll;
    private double? _pendingBatchEditClientX;
    // Key events already sent to the grid host can arrive after focus has
    // moved to the newly mounted editor. Keep accepting that in-flight burst
    // until the editor itself reports a key; unlike the focus flag, this does
    // not cause later renders to refocus or reselect the input.
    private bool _batchEditHostKeyHandoffOpen;
    // True while OnAfterRenderAsync is applying focus/selection to a freshly
    // mounted batch editor (owner editor fix 2026-07-24) — blocks re-entry from
    // renders that occur during the await.
    private bool _batchEditFocusInFlight;
    private long _textEditorServerInputCallbacks;
    private long _textEditorServerValueChangedCallbacks;
    private long _textEditorServerKeyDownCallbacks;
    private long _textEditorServerBlurCallbacks;
    private long _textEditorClientBufferedCommitCallbacks;
    // Set once a client-buffered editor is proven to be dispatching typing keys,
    // which only happens when its browser-side binding is not in place.
    private bool _clientBufferedTypingUnattached;
    private bool _batchDropdownOpenOnRender;
    // Live instance of the batch dropdown editor (captured at render). While
    // its list is OPEN, the grid host relays list keys to it — an Enter-opened
    // dropdown leaves DOM focus on the grid host, so its keys arrive here, not
    // at the dropdown's own handlers. Cleared on every batch-edit teardown so
    // a later TEXT-cell edit can never relay into a disposed instance.
    private DropDownListControl<string, GridEditOption>? _batchDropdownEditorRef;
    private TValue? _mouseStartedBatchEditItem;
    private string? _mouseStartedBatchEditField;
    private DateTime _mouseStartedBatchEditUtc = DateTime.MinValue;
    private bool _suppressRetargetedBatchEditClick;
    private TValue? _mouseDownClosedDropdownItem;
    private string? _mouseDownClosedDropdownField;
    private DateTime _mouseDownClosedDropdownUtc = DateTime.MinValue;
    private bool _suppressMouseDownClosedDropdownOpenClick;
    private bool _suppressNextPointerSelectionAfterTypeAheadCommit;
    private bool _deferredTrailingNewRowEnsureRequested;
    private string _batchDropdownTypeSelectBuffer = "";
    private DateTime _batchDropdownTypeSelectLastInputUtc = DateTime.MinValue;
    private static readonly TimeSpan DropdownTypeSelectResetDelay = TimeSpan.FromSeconds(1);

    // Set by BeginEditCellAsync (programmatic edit, e.g. host "New row"): when
    // true the post-render focus is allowed to scroll the cell into view
    // (FocusAsync preventScroll:false) instead of the default preventScroll:true
    // used for mouse-click edits. This is how a newly-added off-screen row is
    // brought into view — pure Blazor focus, NO JavaScript scrollIntoView.
    private bool _pendingBatchEditScrollIntoView;
    private bool _pendingActiveCellScrollIntoView;

    // Element ref for the active batch-edit <input>. Captured in both
    // render paths (grouped + flat) so the post-render focus/select action
    // has something to target.
    private ElementReference _batchEditInputRef;

    // One-shot render suppression: keystrokes the DOM editor fully owns must
    // not re-render the whole grid once per typed character (the editor's
    // keydown EventCallback AND the same key bubbling to the grid host each
    // schedule a render).
    private bool _suppressNextRenderOnce;

    // One-shot: the editor's Enter handler committed THIS physical keypress;
    // its bubble to the host must not re-open the editor (ServerBacked only —
    // ClientBuffered prevents the bubble at the DOM).
    private bool _suppressNextHostEnterEditOpen;

    protected override bool ShouldRender()
    {
        // Window and pointer-paint callbacks promise JS that an acknowledgement token will
        // be painted. A stale editor-owned one-shot suppression must never eat
        // that authoritative render or the client scroll queue can wait forever.
        if (_authoritativeWindowRenderPending || _pointerPaintRenderPending)
        {
            _authoritativeWindowRenderPending = false;
            _pointerPaintRenderPending = false;
            _suppressNextRenderOnce = false;
            return true;
        }

        if (_suppressNextRenderOnce)
        {
            _suppressNextRenderOnce = false;
            // A pending EndUpdateAsync flush rides ordinary renders; suppressing
            // one here could stall the awaiting host until the next unrelated
            // render (typing keys deliberately produce no further grid render).
            if (_columnUpdateFlushTcs != null)
                return true;
            return false;
        }

        return true;
    }

    // Keys the mounted batch editor handles natively (caret editing) — the
    // grid has no work to do for them. Enter/Escape/Tab and vertical arrows
    // keep their grid semantics; horizontal arrows keep the leave-at-edge
    // navigation logic.
    private static bool IsEditorOwnedTypingKey(KeyboardEventArgs e)
    {
        if (e.AltKey || e.CtrlKey || e.MetaKey)
            return false;

        return e.Key is { Length: 1 }
            || e.Key is "Backspace" or "Delete" or "Shift";
    }

    // Bridge-applied characters (typed before the editor's focus round trip
    // lands) must be pushed into the mounted uncontrolled input — its mount
    // snapshot predates them, and the first native oninput would otherwise
    // overwrite everything applied server-side.
    private async Task PushBatchEditorDomValueAsync()
    {
        if (string.IsNullOrEmpty(_batchEditInputRef.Id))
            return;

        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("setBatchEditorValue", _batchEditInputRef, _batchEditValue ?? string.Empty);
        }
        catch { /* editor unmounted mid-bridge */ }
    }

    private async Task SynchronizeClientBufferedBatchEditorValueAsync()
    {
        var editItem = _batchEditItem;
        var editField = _batchEditField;
        if (ResolvedTextEditorTypingBehavior != TextBoxTypingBehavior.ClientBuffered
            || HasSingleCellBulkEditSelection()
            || editItem == null
            || string.IsNullOrWhiteSpace(editField)
            || string.IsNullOrEmpty(_batchEditInputRef.Id))
            return;

        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            var value = await _gridJsModule.InvokeAsync<string?>("getBatchEditorValue", _batchEditInputRef);
            if (IsActiveBatchEditSource(editItem, editField))
                UpdateBatchEditValue(editItem, editField, value ?? string.Empty);
        }
        catch
        {
            // The click may have removed the editor while the read was in flight.
        }
    }

    // Lazy-imported ES module from wwwroot/grid-control.js, requested through
    // ImportGridJsModuleAsync so every caller shares one in-flight import.
    private IJSObjectReference? _gridJsModule;
    private Task<IJSObjectReference>? _gridJsModuleImport;

    // First-render host initialization (InitializeGridInteropAsync). Render passes
    // that overlap on Blazor Server await this same task instead of each issuing
    // the registrations again.
    private Task<bool>? _gridInteropInit;
    private ElementReference _gridHostElement;
    private ElementReference _gridFocusElement;
    private PivotControl<TValue>? _pivotControlRef;
    private DotNetObjectReference<GridControl<TValue>>? _gridDotNetRef;
    private bool _headerDragPreviewRegistered;
    private bool _rowDragSelectionAutoScrollRegistered;
    private bool _gridKeyboardTrapRegistered;
    private bool _gridScrollSyncRegistered;
    private bool _scrollbarActivityRegistered;
    private bool _gridResizeCaptureRegistered;
    private int _autoFocusFirstCellAttempts;
    private bool _initialScrollResetOnFirstRenderPending = true;
    // Opt-in, host-driven: set by RequestScrollToOrigin() and consumed on the NEXT completed
    // render. Nothing in the grid sets it, so a column resize/reorder never scrolls the view.
    private bool _scrollToOriginPending;

    /// <summary>
    /// Ask the grid to return to its origin (top-left) once the next render has landed.
    /// Intended for a host that swaps the whole column set — e.g. a "Layout" picker — where a
    /// stale pixel scroll offset would otherwise point into different columns. Deferred rather
    /// than immediate because the columns rebuild takes several render batches to settle.
    /// </summary>
    public void RequestScrollToOrigin() => _scrollToOriginPending = true;
    private bool _initialScrollResetOnFirstDataPending = true;
    private bool _pendingFirstRowSelection;
    private string? _focusedGroupPath;
    private GroupResult<TValue>? _focusedGroup;
    private int? _lastHostResolvedPageSize;
    private bool _renderPassActive;
    private List<GridColumn>? _renderVisibleColumns;
    private IList<TValue>? _renderRowIndexLookupSource;
    private Dictionary<object, int>? _renderRowIndexLookup;

    private enum GridScrollNavigationKey
    {
        PageUp,
        PageDown,
        Home,
        End
    }

    // Filtering popup
    private string? _filterPopupField;
    private double _filterPopupX;
    private double _filterPopupY;
    private string _filterTextDraft = "";
    private TextFilterOperator _filterOperatorDraft = TextFilterOperator.Contains;
    private string _secondFilterTextDraft = "";
    private TextFilterOperator _secondFilterOperatorDraft = TextFilterOperator.Contains;
    private LogicalFilterOperator _filterLogicalOperatorDraft = LogicalFilterOperator.And;
    private BlankRowFilterMode _blankRowFilterDraft = BlankRowFilterMode.All;
    private bool _filterPopupAutoApply = true;
    private HashSet<string> _filterCheckedDraft = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextFilterOperator> _filterOperatorDraftsByField = new(StringComparer.OrdinalIgnoreCase);
    private IEnumerable<TValue>? _lastFilterDataSource;
    private DataSourceSelectionSignature _lastFilterDataSourceSignature;
    private bool _filterDataSourceCaptured;
    private ElementReference _filterConditionInputRef;
    private FilterPopupFocusTarget? _pendingFilterPopupFocusTarget;
    private int _filterPopupDraftGeneration;                  // @key of every popup box; bump = re-seed from the drafts
    private FilterPopupFocusTarget? _filterPopupAutoFocusTarget; // the re-mounted box that takes focus
    private bool _filterPopupDragRegistered;                  // registerFilterPopupDrag once per popup
    private bool _filterPopupApplyRejected;                   // the last popup apply was refused
    private bool _filterPopupCommitApplyRejected;             // the apply of the commit just made was refused
    private bool? _filterSelectAllPressIntent;                // what the press on (Select All) will do
    // Bumped when a column's filter is cleared (per field) or every filter is
    // reset or restored (all fields): an apply still waiting on the host's
    // Filtering handler must not write its value over the clear.
    private readonly Dictionary<string, int> _filterClearEpochs = new(StringComparer.OrdinalIgnoreCase);
    private int _filterClearEpoch;
    private readonly Dictionary<FilterPopupFocusTarget, EventCallback<string?>> _filterPopupCommitCallbacks = new();
    private readonly Dictionary<FilterPopupFocusTarget, EventCallback<KeyboardEventArgs>> _filterPopupKeyDownCallbacks = new();
    private readonly Dictionary<FilterPopupFocusTarget, EventCallback<MouseEventArgs>> _filterPopupSearchCallbacks = new();
    private TextBoxControl? _filterConditionBox;               // the mounted box of each target (search button)
    private TextBoxControl? _secondFilterConditionBox;
    private TextBoxControl? _filterChecklistSearchBox;
    private string FilterPopupHintId => $"{_accessibleGridDomId}-filter-hint";
    private string FilterPopupCssClass => SearchAsYouType ? "fx-filter-popup" : "fx-filter-popup fx-filter-popup-commit";
    private CancellationTokenSource? _filterPopupTypingCts;    // search as you type: the pending apply
    private bool _filterPopupTypedSearchPending;               // the typed search has not selected its matches yet
    private readonly Dictionary<FilterPopupFocusTarget, Action<string?>> _filterPopupTypedCallbacks = new();
    private readonly Dictionary<FilterPopupFocusTarget, EventCallback> _filterPopupLeftCallbacks = new();
    private int _filterPopupCallbackGeneration = -1;          // the generation the cached callbacks carry
    private Action<ElementReference>? _captureFilterConditionInput;
    private Action<ElementReference> CaptureFilterConditionInput =>
        _captureFilterConditionInput ??= element => _filterConditionInputRef = element;
    private IEnumerable<TValue>? _lastSelectionDataSource;
    private DataSourceSelectionSignature _lastSelectionDataSourceSignature;
    private bool _selectionDataSourceCaptured;
    private string FilterPopupStyle =>
        string.Create(CultureInfo.InvariantCulture,
            $"left:clamp(8px,{_filterPopupX + 8}px,calc(100vw - 360px));top:clamp(8px,{_filterPopupY + 10}px,calc(100vh - 440px));");

    private enum FilterPopupFocusTarget
    {
        ConditionInput,
        SecondConditionInput,
        ChecklistSearchInput,
        NumericMinInput,
        NumericMaxInput
    }

    // Type-ahead buffer (multi-select numeric input)
    private string _typeAheadBuffer = "";
    private bool _rowSelectionTypeAheadTargetCaptured;
    private string? _rowSelectionTypeAheadTargetField;

    private readonly record struct DataSourceSelectionSignature(int Count, int Fingerprint);

    // Search
    private string? SearchText;
    private string? _exportStatusMessage;
    private int _exportStatusGeneration;
    private string? _validationStatusMessage;

    // ── Grouping State ───────────────────────────────────────────────────
    private readonly List<GroupDescriptor> _groupDescriptors = new();
    private string? _draggingColumnField;
    private string? _draggingGroupChipField;
    private bool _dragOverGroupArea;
    private string? _dragOverHeaderField;
    private bool _dragInsertAfterTarget;
    private string? _lastHeaderDragSourceField;
    private DateTime _lastHeaderDragStartedUtc;
    private int _headerDragGeneration;

    // ── Resize State ─────────────────────────────────────────────────────
    private GridColumn? _resizingCol;
    private double _resizeStartX;
    private double _resizeStartWidth;
    // Set once a column-resize press moves past GripJitterPx. Until then the host's own
    // mousemove follows the press and no overlay covers the grip; after it the overlay alone
    // carries the drag, so each move renders once.
    private bool _columnResizeDragged;
    private bool _gripAutoFitHandled;

    // A grip press is never a header click. The click that follows it reaches the <th> when
    // the release drifts off the grip, or when a best fit has moved the divider from under the
    // pointer. Events of one circuit arrive in order, so the press always sets this before its
    // click is handled; the next press anywhere else in the grid clears it.
    private bool _suppressHeaderClickAfterGripPress;

    // Double-click on the grip is detected from two mousedowns rather than from the
    // DOM's dblclick event — see GripDoubleClickDetector (shared with TreeGridControl).
    private readonly GripDoubleClickDetector _gripClicks = new();

    /// <summary>Movement under this many px is hand tremor, not a resize.</summary>
    private const double GripJitterPx = 6;
    private TValue? _resizingRowItem;
    private int _resizingRowIndex = -1;
    private double _rowResizeStartY;
    private double _rowResizeStartHeight;
    private readonly Dictionary<int, double> _runtimeRowHeights = new();
    private bool _autoWidthPending = true;
    private TValue? _rowReorderDragItem;
    private int _rowReorderDragSourceIndex = -1;
    private int _rowReorderDragTargetIndex = -1;
    private bool _isRowReorderDragging;

    // ── Computed Properties ──────────────────────────────────────────────

    private bool ShowCheckboxColumn =>
        SelectionSettingsRef?.CheckboxOnly == true || SelectionSettingsRef?.ShowCheckboxes == true ||
        VisibleColumns.Any(c => c.Type == ColumnType.CheckBox && string.IsNullOrEmpty(c.Field));

    private bool ShowRowReorderColumn =>
        AllowRowReorder && !(AllowGrouping && _groupDescriptors.Count > 0);

    private bool ShowRowSelectorHandleColumn =>
        ShowRowSelectorHandle && !(AllowGrouping && _groupDescriptors.Count > 0);

    private const int RowReorderColumnWidth = 22;

    private string RowReorderColumnStyle =>
        $"width:{RowReorderColumnWidth}px;min-width:{RowReorderColumnWidth}px;max-width:{RowReorderColumnWidth}px;";

    private int ResolvedRowSelectorHandleWidth =>
        Math.Clamp(RowSelectorHandleWidth, 12, 40);

    private string RowSelectorHandleColumnStyle =>
        $"width:{ResolvedRowSelectorHandleWidth}px;min-width:{ResolvedRowSelectorHandleWidth}px;max-width:{ResolvedRowSelectorHandleWidth}px;";

    private FilterType ResolvedFilterType =>
        FilterSettingsRef?.Type ?? FilterType.FilterBar;

    private bool UseDefaultHeaderFilterIcon =>
        string.IsNullOrWhiteSpace(HeaderFilterIcon);

    private string ResolvedHeaderFilterIcon => HeaderFilterIcon;

    private int ResolvedPageSize =>
        PageSettingsRef != null
            ? Math.Max(0, PageSettingsRef.PageSize)
            : Math.Max(0, PageSize);

    private int[] ResolvedPageSizes =>
        PageSettingsRef?.PageSizes is { Length: > 0 }
            ? PageSettingsRef.PageSizes
            : (PageSizes is { Length: > 0 } ? PageSizes : [25, 50, 100, 200]);

    private int ResolvedPageButtonCount =>
        PageSettingsRef?.PageCount is > 0
            ? PageSettingsRef.PageCount
            : (PageButtonCount > 0 ? PageButtonCount : 5);

    private bool IsPagingActive =>
        !UsesItemsProvider
        && !_pivotMode
        && _pageState.PageSize > 0
        && (AllowPaging || (AutoPageRowThreshold > 0 && string.IsNullOrWhiteSpace(Height) && _pageState.TotalRecords > AutoPageRowThreshold));

    private IEnumerable<GridColumn> VisibleColumns
    {
        get
        {
            var cols = EffectiveColumns.Where(IsColumnVisible);
            if (HideGroupedColumns && _groupDescriptors.Count > 0)
            {
                var groupedFields = _groupDescriptors.Select(g => g.Field).ToHashSet(StringComparer.OrdinalIgnoreCase);
                cols = cols.Where(c => !groupedFields.Contains(c.Field));
            }
            return cols;
        }
    }

    private long _renderPassStartTimestamp;

    private void BeginGridRenderPass()
    {
        _renderPassStartTimestamp = GridRenderDiagnostics.BeginPass();
        if (_deferredScrollDiagnosticsPendingToken != 0)
        {
            _deferredScrollDiagnosticsActiveToken = _deferredScrollDiagnosticsPendingToken;
            _deferredScrollDiagnosticsPendingToken = 0;
            _deferredScrollRenderQueueMs = _deferredScrollRenderRequestedTimestamp == 0
                ? 0
                : ElapsedMilliseconds(_deferredScrollRenderRequestedTimestamp);
            _deferredScrollGroupedBuildMs = 0;
            _deferredScrollGroupedEntryCount = 0;
        }
        SyncPendingColumnStructure();
        SyncGroupDescriptorCaptions();
        EnsureAutoColumnWidthsBeforeRender();
        UpdateFrozenColumnOffsets();
        PrepareBlazorServerOptimizationForRender();
        BeginColumnVirtualizationRenderPass();
        BeginCellHandlerRenderPass();
        BeginRowHandlerRenderPass();
        _renderPassActive = true;
        _renderVisibleColumns = null;
        ClearPassViewMemos();
        _renderRowIndexLookupSource = null;
        _renderRowIndexLookup = null;
    }

    private void EndGridRenderPass()
    {
        var renderBuildMs = GridRenderDiagnostics.EndPass(_renderPassStartTimestamp);
        if (_deferredScrollDiagnosticsActiveToken != 0)
        {
            _deferredScrollRenderBuildMs = renderBuildMs;
            _deferredScrollWindowStart = _winStart;
            _deferredScrollWindowCount = _winCount;
            _deferredScrollWindowMode = UseGroupedRowWindowing
                ? "grouped"
                : UseRowWindowing ? "flat" : "none";
            _deferredScrollDiagnosticsToken = _deferredScrollDiagnosticsActiveToken;
            _deferredScrollDiagnosticsActiveToken = 0;
        }
        _renderPassActive = false;
        EndBlazorServerOptimizationRenderPass();
        _renderVisibleColumns = null;
        _renderRowIndexLookupSource = null;
        _renderRowIndexLookup = null;
    }

    private IReadOnlyList<GridColumn> GetRenderVisibleColumns()
    {
        if (!_renderPassActive)
            return VisibleColumns.ToList();

        return _renderVisibleColumns ??= VisibleColumns.ToList();
    }

    private IEnumerable<GridColumn> EffectiveColumns
        => GetEffectiveColumns();

    #pragma warning disable BL0005 // Transient non-rendered columns mirror host schema when data is empty.
    private static GridColumn CreateTransientColumn(ChooseColumnDescriptor column) => new()
    {
        Field = column.Field,
        HeaderText = string.IsNullOrWhiteSpace(column.Header) ? column.Field : column.Header,
        Visible = column.Visible
    };
    #pragma warning restore BL0005

    /// <summary>
    /// Current declared column set, including metadata-generated columns when
    /// <see cref="AutoGenerateColumns"/> is enabled. With auto-generation off,
    /// this preserves the legacy contract of exposing the registered container.
    /// </summary>
    public IReadOnlyList<GridColumn> Columns => AutoGenerateColumns
        ? GetEffectiveColumns()
        : _columnsContainer?.Columns ?? Array.Empty<GridColumn>();

    private bool AllRowsSelected
    {
        get
        {
            if (UsesProviderGrouping)
            {
                var loadedRows = GetVisibleRowItems();
                return loadedRows.Count > 0 && loadedRows.All(item => _selectedItems.Contains(item));
            }

            var rows = _renderPassActive ? GetPassFlatRows() : _passFlatRows;
            if (rows != null)
                return rows.Count > 0 && rows.All(item => _selectedItems.Contains(item));
            return PagedData.Any() && PagedData.All(item => _selectedItems.Contains(item));
        }
    }

    private bool ShouldHideGridContentForNoVisibleColumns =>
        !VisibleColumns.Any()
        && Columns.Count > 0;

    private EventCallback<bool> SelectAllCheckedChanged =>
        EventCallback.Factory.Create<bool>(this, (bool value) => ToggleSelectAll(value));

    private int GroupedPlaceholderCount =>
        (AllowGrouping && HideGroupedColumns) ? GroupedLayoutColumns.Count : 0;

    private int TotalColumnCount =>
        VisibleColumns.Count()
        + (ShowCheckboxColumn ? 1 : 0)
        + (ShowDetailExpandColumn ? 1 : 0)
        + (ShowRowReorderColumn ? 1 : 0)
        + (ShowRowSelectorHandleColumn ? 1 : 0)
        + GroupedPlaceholderCount;

    private IReadOnlyList<GridColumn> GroupedLayoutColumns
    {
        get
        {
            if (!(AllowGrouping && HideGroupedColumns) || _groupDescriptors.Count == 0)
                return Array.Empty<GridColumn>();

            var result = new List<GridColumn>(_groupDescriptors.Count);
            foreach (var gd in _groupDescriptors)
            {
                var col = Columns.FirstOrDefault(c => string.Equals(c.Field, gd.Field, StringComparison.OrdinalIgnoreCase));
                if (col != null)
                    result.Add(col);
            }
            return result;
        }
    }

    private bool HasAnyData
    {
        get
        {
            if (UsesProviderGrouping)
                return _providerRootGroups.Count > 0
                    || IsItemsProviderLoading
                    || ItemsProviderLastError is not null;

            if (UsesItemsProvider)
                return _providerTotalCount > 0
                    || _providerWindowItems.Count > 0
                    || IsItemsProviderLoading
                    || ItemsProviderLastError is not null;

            if (AllowGrouping && _groupDescriptors.Count > 0)
            {
                if (_renderPassActive || _passGroups != null)
                    return GetPassGroups().Count > 0;
                return GroupedData.Any();
            }
            if (_renderPassActive || _passFlatRows != null)
                return GetPassFlatRows().Count > 0;
            return PagedData.Any();
        }
    }

    // ── Data Pipeline: DataSource → Filter → Search → Sort → Page ────────

    private IEnumerable<TValue> FilteredData
    {
        get
        {
            if (UsesItemsProvider)
                return _providerWindowItems;

            var data = DataSource ?? Enumerable.Empty<TValue>();

            // Apply column filters
            foreach (var kvp in _columnStates)
            {
                var colField = kvp.Key;
                var state = kvp.Value;

                var hasFirstCondition = !string.IsNullOrWhiteSpace(state.FilterValue)
                    || IsValueOptionalFilterOperator(state.FilterOperator);
                var hasSecondCondition = EnableAdvancedFilterPopup
                    && (!string.IsNullOrWhiteSpace(state.SecondFilterValue)
                        || IsValueOptionalFilterOperator(state.SecondFilterOperator));
                if (hasFirstCondition
                    || hasSecondCondition
                    || (EnableBlankRowFilter && state.BlankRowFilter != BlankRowFilterMode.All))
                {
                    var filterVal = state.FilterValue ?? "";
                    var op1 = state.FilterOperator;
                    var filterVal2 = state.SecondFilterValue ?? "";
                    var op2 = state.SecondFilterOperator;
                    var logic = state.LogicalFilterOperator;
                    var blankMode = state.BlankRowFilter;
                    var col = FindColumnByField(colField);
                    data = data.Where(item =>
                    {
                        var rawVal = GetFilterRawValue(item, colField)?.ToString() ?? "";
                        var displayText = GetFilterDisplayText(item, col, rawVal);

                        if (EnableBlankRowFilter && blankMode != BlankRowFilterMode.All)
                        {
                            bool isBlank = string.IsNullOrWhiteSpace(rawVal) && string.IsNullOrWhiteSpace(displayText);
                            if (blankMode == BlankRowFilterMode.BlanksOnly && !isBlank)
                                return false;
                            if (blankMode == BlankRowFilterMode.NonBlanksOnly && isBlank)
                                return false;
                        }

                        if (hasFirstCondition && hasSecondCondition)
                        {
                            bool cond1 = PassesDisplayAwareTextFilter(rawVal, displayText, filterVal, op1);
                            bool cond2 = PassesDisplayAwareTextFilter(rawVal, displayText, filterVal2, op2);
                            bool overall = logic == LogicalFilterOperator.And ? (cond1 && cond2) : (cond1 || cond2);
                            if (!overall) return false;
                        }
                        else if (hasFirstCondition
                            && !PassesDisplayAwareTextFilter(rawVal, displayText, filterVal, op1))
                            return false;
                        else if (hasSecondCondition
                            && !PassesDisplayAwareTextFilter(rawVal, displayText, filterVal2, op2))
                            return false;
                        return true;
                    });
                }

                if (state.UseCheckedFilter)
                {
                    // Membership must use the active comparison; a set built under
                    // another comparer (the model default is ordinal) is re-keyed
                    // once per pass.
                    var checkedVals = state.CheckedFilterValues.Comparer.Equals(FilterTextComparer)
                        ? state.CheckedFilterValues
                        : new HashSet<string>(state.CheckedFilterValues, FilterTextComparer);
                    data = data.Where(item =>
                        checkedVals.Contains(GetFilterRawValue(item, colField)?.ToString() ?? ""));
                }

                if (state.UseNumericRangeFilter || state.UseNumericBoundsFilter)
                {
                    var ranges = state.UseNumericRangeFilter
                        ? GetNumericFilterRanges(colField)
                        : Array.Empty<NumericFilterRange>();
                    data = data.Where(item => PassesNumericFilter(colField, GetFilterRawValue(item, colField), state, ranges));
                }
            }

            // Apply expression filter from the group-drop search button.
            if (_expressionFilterRoot != null)
            {
                data = data.Where(PassesExpressionFilter);
            }

            // Apply in-header and advanced column filters.
            if (_simpleColumnFilters.Count > 0
                || _columnAdvancedFilters.Values.Any(IsAdvancedFilterCriteriaActive)
                || _columnCheckboxFilters.Count > 0)
            {
                data = data.Where(PassesColumnFilters);
            }

            // Apply global search
            if (!string.IsNullOrEmpty(SearchText))
            {
                var searchValue = SearchText;
                data = data.Where(item =>
                    VisibleColumns.Any(col =>
                    {
                        var val = GetColumnSearchText(item, col);
                        return val.Contains(searchValue, FilterTextComparison);
                    }));
            }

            return data;
        }
    }

    private IEnumerable<TValue> SortedData
    {
        get
        {
            // Provider rows already satisfy the provider-neutral query
            // descriptor. Re-sorting only the loaded range would be incorrect.
            if (UsesItemsProvider)
                return _providerWindowItems;

            var data = FilteredData;
            var sorts = GetActiveSortDescriptors();
            if (sorts.Length > 0)
            {
                var rows = data.ToList();
                var regularRows = rows.Where(item => !IsPinnedTrailingNewRow(item));
                var pinnedRows = rows.Where(IsPinnedTrailingNewRow);

                // Descriptor order is the visible sort-priority order and is
                // also sent to ItemsProvider. OrderBy establishes priority 1;
                // every later descriptor must refine ties via ThenBy.
                data = GridLocalSortPipeline.Apply(
                        regularRows,
                        sorts,
                        static (item, sortField) => GetSortKeyValue(item, sortField),
                        GridSortKeyComparer.Instance)
                    .Concat(pinnedRows);
            }
            return data;
        }
    }

    private GridSortDescriptor[] GetActiveSortDescriptors()
    {
        _sortPriorityFields.RemoveAll(field =>
            !_columnStates.TryGetValue(field, out var state) || !state.SortDirection.HasValue);

        // Compatibility for state set before this ordered list existed: append
        // any active descriptor that has not yet been observed.
        foreach (var pair in _columnStates)
        {
            if (pair.Value.SortDirection.HasValue
                && !_sortPriorityFields.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                _sortPriorityFields.Add(pair.Key);
            }
        }

        return _sortPriorityFields
            .Select(field => new GridSortDescriptor(field, _columnStates[field].SortDirection!.Value))
            .ToArray();
    }

    private void EnsureSortPriority(string field)
    {
        if (!_sortPriorityFields.Contains(field, StringComparer.OrdinalIgnoreCase))
            _sortPriorityFields.Add(field);
    }

    private void RemoveSortPriority(string field) =>
        _sortPriorityFields.RemoveAll(candidate =>
            string.Equals(candidate, field, StringComparison.OrdinalIgnoreCase));

    private static object? GetSortKeyValue(object? item, string field)
        => NormalizeSortValue(GetPropertyValue(item, field));

    private GridColumn? FindColumnByField(string? field)
    {
        if (string.IsNullOrWhiteSpace(field))
            return null;

        return EffectiveColumns.FirstOrDefault(c => string.Equals(c.Field, field, StringComparison.OrdinalIgnoreCase));
    }

    private static object? NormalizeSortValue(object? value)
    {
        if (value is null or DBNull)
            return null;

        if (value is string || value is IComparable)
            return value;

        if (TryGetDictionaryValue(value, "SortValue", out var dictionarySortValue)
            || TryGetDictionaryValue(value, "DisplayValue", out dictionarySortValue)
            || TryGetDictionaryValue(value, "DisplayText", out dictionarySortValue)
            || TryGetDictionaryValue(value, "Text", out dictionarySortValue)
            || TryGetDictionaryValue(value, "Name", out dictionarySortValue)
            || TryGetDictionaryValue(value, "VendorName", out dictionarySortValue)
            || TryGetDictionaryValue(value, "Description", out dictionarySortValue)
            || TryGetDictionaryValue(value, "Value", out dictionarySortValue))
        {
            return ReferenceEquals(dictionarySortValue, value)
                ? ConvertSortFallbackToString(value)
                : NormalizeSortValue(dictionarySortValue);
        }

        foreach (var memberName in SortDisplayMemberNames)
        {
            var accessor = GetPropertyAccessor(value.GetType(), memberName);
            if (accessor?.CanRead != true)
                continue;

            object? memberValue;
            try
            {
                memberValue = accessor.Getter!(value);
            }
            catch
            {
                continue;
            }

            return ReferenceEquals(memberValue, value)
                ? ConvertSortFallbackToString(value)
                : NormalizeSortValue(memberValue);
        }

        return ConvertSortFallbackToString(value);
    }

    private static readonly string[] SortDisplayMemberNames =
    [
        "SortValue",
        "DisplayValue",
        "DisplayText",
        "Text",
        "Name",
        "VendorName",
        "Description",
        "Value"
    ];

    private static string ConvertSortFallbackToString(object? value)
    {
        if (value is null or DBNull)
            return string.Empty;

        try
        {
            return Convert.ToString(value, CultureInfo.CurrentCulture) ?? string.Empty;
        }
        catch
        {
            return value.ToString() ?? string.Empty;
        }
    }

    private sealed class GridSortKeyComparer : IComparer<object?>
    {
        public static readonly GridSortKeyComparer Instance = new();

        public int Compare(object? x, object? y)
        {
            x = NormalizeSortValue(x);
            y = NormalizeSortValue(y);

            if (ReferenceEquals(x, y))
                return 0;

            if (x is null)
                return -1;

            if (y is null)
                return 1;

            if (x is string xText && y is string yText)
                return StringComparer.CurrentCultureIgnoreCase.Compare(xText, yText);

            if (x is not string && y is not string
                && x.GetType() != y.GetType()
                && TryConvertToDecimal(x, out var xNumber)
                && TryConvertToDecimal(y, out var yNumber))
            {
                return xNumber.CompareTo(yNumber);
            }

            if (x.GetType() == y.GetType() && x is IComparable sameTypeComparable)
            {
                try
                {
                    return sameTypeComparable.CompareTo(y);
                }
                catch
                {
                    // Fall through to the string comparer for unusual IComparable implementations.
                }
            }

            if (x is IComparable xComparable)
            {
                try
                {
                    return xComparable.CompareTo(y);
                }
                catch
                {
                    // Incompatible mixed types fall through to display string comparison.
                }
            }

            if (y is IComparable yComparable)
            {
                try
                {
                    return -yComparable.CompareTo(x);
                }
                catch
                {
                    // Incompatible mixed types fall through to display string comparison.
                }
            }

            return StringComparer.CurrentCultureIgnoreCase.Compare(
                ConvertSortFallbackToString(x),
                ConvertSortFallbackToString(y));
        }
    }

    private bool IsPinnedTrailingNewRow(TValue item)
    {
        return _hasTrailingNewRowItem
            && EqualityComparer<TValue>.Default.Equals(item, _trailingNewRowItem!)
            && IsTrackedTrailingNewRowStillBlank(item);
    }

    private IEnumerable<TValue> PagedData
    {
        get
        {
            if (UsesItemsProvider)
            {
                _pageState.TotalRecords = Math.Max(0, _providerTotalCount);
                return _providerWindowItems;
            }

            var data = SortedData;
            _pageState.TotalRecords = data.Count();
            EnsureCurrentPageInRange();

            if (!IsPagingActive)
                return data;

            return data
                .Skip((_pageState.CurrentPage - 1) * _pageState.PageSize)
                .Take(_pageState.PageSize);
        }
    }

    // ── Per-pass view memos ─────────────────────────────────────────────
    // The pipeline getters above are DEFERRED LINQ with side effects; before
    // these memos one render pass evaluated the full DataSource→Filter→Sort
    // (→Group) chain 3-4 times (body row list, HasAnyData, footer aggregates,
    // select-all header state — and a grouped windowed pass rebuilt the whole
    // group tree twice). Cleared at BeginGridRenderPass; deliberately KEPT
    // after the pass so OnAfterRender consumers read the just-rendered state.
    private List<TValue>? _passSortedRows;
    private IList<TValue>? _passFlatRows;
    private List<GroupResult<TValue>>? _passGroups;
    private List<GroupedDisplayEntry>? _passGroupedStream;

    private void ClearPassViewMemos()
    {
        _passSortedRows = null;
        _passFlatRows = null;
        _passGroups = null;
        _passGroupedStream = null;
    }

    /// <summary>Filter+sort, materialized once per render pass.
    /// (A cross-render snapshot was tried here and REVERTED 2026-08-28: reusing
    /// the same list instance across authoritative window renders made a fast
    /// fling's white-gap settle in >4s instead of ~1.1s on the 50k bench —
    /// mechanism unidentified. Re-attempt only with the fling scenario in the
    /// bench suite.)</summary>
    private List<TValue> GetPassSortedRows()
        => _passSortedRows ??= SortedData.ToList();

    /// <summary>The flat body row list for this pass (server fast path, else
    /// filter+sort+page). Also performs PagedData's TotalRecords/paging
    /// side effects exactly once — and, unlike the old getter chain, never
    /// enumerates the sorted view twice (Count() + ToList() both fully
    /// executed the deferred OrderBy).</summary>
    private IList<TValue> GetPassFlatRows()
    {
        if (_passFlatRows != null)
            return _passFlatRows;

        if (UsesItemsProvider)
        {
            _pageState.TotalRecords = Math.Max(0, _providerTotalCount);
            return _passFlatRows = _providerWindowItems as IList<TValue>
                ?? _providerWindowItems.ToList();
        }

        var fast = GetBlazorServerRenderRows();
        if (fast != null)
        {
            _pageState.TotalRecords = fast.Count;
            return _passFlatRows = fast;
        }

        var sorted = GetPassSortedRows();
        _pageState.TotalRecords = sorted.Count;
        EnsureCurrentPageInRange();
        if (!IsPagingActive)
            return _passFlatRows = sorted;

        return _passFlatRows = sorted
            .Skip((_pageState.CurrentPage - 1) * _pageState.PageSize)
            .Take(_pageState.PageSize)
            .ToList();
    }

    /// <summary>The group tree for this pass, built once from the sorted memo.</summary>
    private List<GroupResult<TValue>> GetPassGroups()
    {
        if (_passGroups != null)
            return _passGroups;

        if (_groupDescriptors.Count == 0)
            return _passGroups = new List<GroupResult<TValue>>();

        if (UsesProviderGrouping)
        {
            _pageState.TotalRecords = Math.Max(0, _providerTotalCount);
            return _passGroups = _providerRootGroups.ToList();
        }

        var data = GetPassSortedRows();
        _pageState.TotalRecords = data.Count;
        return _passGroups = BuildGroups(data, 0, "").ToList();
    }

    /// <summary>The flattened grouped display stream (and its pixel prefix
    /// array) for this pass, built once.</summary>
    private List<GroupedDisplayEntry> GetPassGroupedStream()
        => _passGroupedStream ??= BuildGroupedDisplayStream();

    private IEnumerable<TValue> PivotData
    {
        get
        {
            var data = FilteredData.ToList();
            _pageState.TotalRecords = data.Count;
            return data;
        }
    }

    private string GridRowCountText => _pageState.TotalRecords == 1
        ? "1 row"
        : $"{_pageState.TotalRecords:N0} rows";

    // ── Custom row windowing (flat, bounded-height path) ─────────────────
    //
    // Replaces Blazor's <Virtualize>. Its IntersectionObserver did NOT track
    // scrolling inside this <table> grid (verified: scroll frozen), so we drive
    // the visible window ourselves from scrollTop/clientHeight: render only the
    // rows in (and near) the viewport, bracketed by two zero-content spacer rows
    // whose heights stand in for the un-rendered rows above and below. The only
    // browser dependency is a tiny rAF-throttled scroll-position reader in
    // grid-control.js (registerGridWindowScroll) — reading scrollTop/clientHeight
    // has no Blazor equivalent (the geometry exception to minimize-JS).

    /// <summary>Overscan rows kept above and below the visible slice so a fast
    /// flick never outruns the render. Acts as the CEILING when
    /// <see cref="WindowOverscanCellBudget"/> is active.</summary>
    [Parameter] public int WindowOverscanRows { get; set; } = 60;

    /// <summary>Per-side overscan budget in CELLS (rows × visible columns). The
    /// per-step build/wire cost of a window shift tracks cells, not rows — a
    /// 6-column grid and a 29-column grid should not both render 60 extra rows
    /// per side. Effective overscan = clamp(budget / visibleColumns,
    /// min(15, WindowOverscanRows), WindowOverscanRows), so narrow grids keep
    /// their full row overscan (the ceiling) and wide grids shrink toward a
    /// 15-row floor. 0 disables the budget (pure row-based overscan).</summary>
    [Parameter] public int WindowOverscanCellBudget { get; set; } = 900;

    /// <summary>The overscan actually used by the window math, the refresh
    /// guard and the JS controller registration, after the cell budget.</summary>
    private int EffectiveWindowOverscanRows
    {
        get
        {
            var baseRows = Math.Max(0, WindowOverscanRows);
            var budget = WindowOverscanCellBudget;
            if (budget <= 0 || baseRows == 0)
                return baseRows;

            var cols = 0;
            foreach (var _ in VisibleColumns) cols++;
            if (cols <= 0)
                return baseRows;

            var floor = Math.Min(15, baseRows);
            return Math.Clamp(budget / cols, floor, baseRows);
        }
    }

    /// <summary>
    /// Rows buffered above and below the destination for a release-only thumb
    /// commit. The destination viewport is frozen until this render arrives, so
    /// shipping the full live-scroll overscan only makes the release batch wider
    /// and slower. The resolved value is never below the refresh guard and never
    /// above <see cref="WindowOverscanRows"/>.
    /// </summary>
    [Parameter] public int DeferredScrollOverscanRows { get; set; } = 20;

    /// <summary>VB6 FlexGrid ScrollTrack. True tracks the vertical thumb live.
    /// False uses a browser-owned proxy thumb: the thumb previews locally while
    /// the committed grid viewport remains frozen, then one server call renders
    /// and applies the destination window on release.</summary>
    [Parameter] public bool ScrollTrack { get; set; } = true;

    /// <summary>
    /// Multiplier applied once to normalized vertical wheel/trackpad input when
    /// the ScrollTrack=false proxy owns vertical scrolling. A value of 0.75
    /// reduces travel by 25 percent without changing thumb, arrow, keyboard,
    /// page, or horizontal scrolling. Defaults to native-equivalent travel.
    /// </summary>
    [Parameter] public double WheelScrollScale { get; set; } = 1d;

    /// <summary>
    /// Progressively resists wheel/trackpad movement inside the populated-edge
    /// prefetch zone instead of arriving at the boundary at full speed. The
    /// rendered viewport always remains inside real rows; the ordinary boundary
    /// guard remains the final fallback if geometry is unavailable or invalid.
    /// Evaluated only when <see cref="EnableScrollBoundaryGuard"/> is enabled.
    /// </summary>
    [Parameter] public bool EnableScrollBoundarySlowdown { get; set; }

    /// <summary>
    /// Learns a browser-local per-grid wheel rate from the safe-edge pixels each
    /// row-window response supplies and its end-to-end DOM acknowledgement time.
    /// A viewport-sized provisional cap is used until measured; the learned
    /// pixels-per-millisecond rate is applied using the real event interval.
    /// Lower measured capacity immediately limits credit refill and becomes the
    /// next gesture's learned rate; increases wait for a later gesture. Verified
    /// no-progress congestion may halve only the current rate. Requires boundary
    /// guard and slowdown.
    /// </summary>
    [Parameter] public bool EnableAdaptiveWheelScrollPacing { get; set; }

    /// <summary>
    /// Prevents wheel and trackpad momentum from exposing an unrendered window
    /// spacer while <see cref="ScrollTrack"/> is false. Motion remains live while
    /// the requested viewport is backed by rendered rows; at the edge it pauses
    /// on the last populated row and resumes after the next server window arrives.
    /// Opt-in while the behavior is evaluated in the FlexCore bench.
    /// </summary>
    [Parameter] public bool EnableScrollBoundaryGuard { get; set; }

    /// <summary>
    /// Enables browser-local wheel-window benchmark telemetry. Off by default so
    /// ordinary ScrollTrack=false grids do not pay animation-frame geometry
    /// sampling costs. The Edit Model bench enables it for both guard OFF and ON
    /// runs to keep the comparison symmetrical.
    /// </summary>
    [Parameter] public bool EnableScrollBoundaryTelemetry { get; set; }

    /// <summary>
    /// Bench-only delay applied to row-window callbacks. This is component scoped
    /// (never static) and models a slow circuit/server response without affecting
    /// another grid, circuit, or user. It does not claim to emulate bandwidth.
    /// </summary>
    [Parameter] public int DiagnosticWindowScrollDelayMs { get; set; }

    /// <summary>
    /// Minimum source row count before custom row windowing is enabled. A value
    /// of zero preserves the existing behavior. Picker dialogs can opt in to a
    /// threshold so short lists avoid measurement and window-registration work.
    /// </summary>
    [Parameter] public int MinimumRowsForWindowing { get; set; }

    /// <summary>Only refresh the row window after scrolling close to the
    /// buffered edge; this avoids a Blazor render for every row of scroll.</summary>
    private int WindowRefreshGuardRows => EffectiveWindowOverscanRows / 3;

    /// <summary>
    /// Small, bounded slice advance used only after the browser has proved that
    /// the normal near-edge heuristic made no visible progress.
    /// </summary>
    private int BoundaryRecoveryStepRows =>
        Math.Max(1, (Math.Max(1, WindowRefreshGuardRows) + 2) / 3);

    private int DeferredScrollReleaseOverscanRows => Math.Min(
        Math.Max(0, EffectiveWindowOverscanRows),
        Math.Max(Math.Max(0, DeferredScrollOverscanRows), Math.Max(0, WindowRefreshGuardRows)));

    /// <summary>First rendered ABSOLUTE row index into the paged/sorted list.</summary>
    private int _winStart;

    /// <summary>Rows to render (visible + overscan). Defaults large so the FIRST
    /// paint has a full buffered window before the initial scroll callback
    /// right-sizes it to the real viewport height.</summary>
    private int _winCount = 180;   // resized from WindowOverscanRows after the first scroll sync

    /// <summary>The vertical scroll container (<c>.fx-grid-content</c>,
    /// <c>overflow:auto</c>, bounded by <see cref="Height"/>). The scroll reader
    /// attaches here.</summary>
    private ElementReference _scrollElement;
    private ElementReference _deferredScrollLaneElement;
    private ElementReference _deferredScrollThumbElement;

    /// <summary>Callback ref handed to the JS bindings that invoke back into
    /// this grid (window scroll reader, client navigation preview).</summary>
    private DotNetObjectReference<GridControl<TValue>>? _windowSelfRef;

    /// <summary>True once the scroll listener has been attached for this grid.</summary>
    private bool _windowScrollRegistered;

    /// <summary>
    /// Release-only scrollbar handoff. JS previews the proxy thumb without
    /// touching scrollTop, then asks C# to render the destination slice. These
    /// attributes are emitted with that render; the JS MutationObserver commits
    /// scrollTop only after the real destination rows are in the DOM.
    /// </summary>
    private long _deferredScrollCommitToken;
    private double _deferredScrollCommitTop;

    /// <summary>
    /// Echo of the latest ordinary wheel-window request that actually changed
    /// the rendered slice. JS uses it as a DOM acknowledgement; the interop
    /// promise can settle before Blazor has patched the corresponding rows.
    /// </summary>
    private long _windowScrollResponseToken;
    private bool _authoritativeWindowRenderPending;

    // Correlated release diagnostics. The values are emitted by the same render
    // that carries the commit token, so browser telemetry can split circuit wait,
    // server window maths, Razor tree construction, and DOM/paint time without a
    // second diagnostic round trip.
    private long _deferredScrollDiagnosticsPendingToken;
    private long _deferredScrollDiagnosticsActiveToken;
    private long _deferredScrollDiagnosticsToken;
    private long _deferredScrollRenderRequestedTimestamp;
    private double _deferredScrollWindowMathMs;
    private double _deferredScrollRenderQueueMs;
    private double _deferredScrollRenderBuildMs;
    private double _deferredScrollGroupedBuildMs;
    private int _deferredScrollGroupedEntryCount;
    private int _deferredScrollWindowStart;
    private int _deferredScrollWindowCount;
    private string _deferredScrollWindowMode = "none";

    /// <summary>Fingerprint of the last rendered list. When it changes (sort,
    /// filter, or DataSource swap) the window offset resets to the top.</summary>
    private int _lastWindowListSignature;

    private bool _preserveRowWindowOnNextListChange;
    private TValue? _preserveRowWindowExpectedLastItem;
    private bool _hasPreserveRowWindowExpectedLastItem;

    /// <summary>Set when the offset was reset to the top; consumed after render to
    /// scroll the container back to the top so the first paint isn't blank.</summary>
    private bool _pendingWindowScrollReset;

    /// <summary>An explicit programmatic row reveal waiting for the requested row
    /// to be present in the rendered DOM.</summary>
    private int? _pendingRowRevealIndex;
    private long _pendingRowRevealToken;
    private int _pendingRowRevealAttempts;
    private bool _initialSelectionRequestCaptured;
    private DataSourceSelectionSignature _lastInitialSelectionDataSourceSignature;
    private int? _lastInitialSelectedRowIndex;
    private bool _pendingInitialSelectionCell;
    private bool _pendingInitialSelectionReady;
    private bool _pendingInitialSelectionFocus;
    private bool _pendingInitialSelectionNotification;

    /// <summary>Real row pitch, header height and scrollport height, measured from the
    /// DOM by <c>measureGridMetrics</c>. 0 until the first measurement succeeds, and
    /// every consumer falls back to its old constant while that is the case.</summary>
    private double _measuredRowHeightPx;
    private double _measuredHeaderPx;
    private double _measuredViewportPx;

    /// <summary>Set once the metrics above hold real numbers. Cleared when the data
    /// source changes, so a reload re-measures (font/theme/row-height can change with it).</summary>
    private bool _gridMetricsMeasured;

    /// <summary>Row-set signature of the last SETTLED read that found no row pitch
    /// (fewer than two rows laid out). The read is not repeated while this still matches
    /// the current rows: it would return the same zeros on every render. A host without
    /// a settled layout reads as null instead and is never recorded here, so it retries
    /// on its next render. Cleared by a data-source change, a host refresh and live
    /// scroll geometry.</summary>
    private int? _gridMetricsAttemptSignature;

    /// <summary>Bumped by every reset that must own the next measurement (data-source
    /// change, host refresh). A read that was in flight across a bump describes the
    /// previous rows and is neither adopted nor recorded.</summary>
    private int _gridMetricsResetGeneration;

    /// <summary>Set by <see cref="ArmGridMetricsRetry"/>; a read that started before the
    /// arm must not record its attempt, or the retry the arm promised is lost.</summary>
    private bool _gridMetricsRetryArmed;

    /// <summary>The scroll reader's last reported geometry, so a row pitch adopted after
    /// the reader's initial sync can re-run the same window computation.</summary>
    private double _lastWindowScrollTop;
    private double _lastWindowClientHeight;

    /// <summary>
    /// Resolved data-row height (px) used to size the spacer rows and translate
    /// scrollTop into a row index. Honors <see cref="RowHeight"/> when the consumer
    /// sets it; otherwise the row pitch MEASURED from the rendered table.
    ///
    /// The old fallback was a hardcoded 16px, which no theme actually produces — real
    /// grids measure ~14px, and some alternate 15.5/16. Every px of error compounds:
    /// scrollTop÷rowHeight picks the wrong first visible row, and the top spacer
    /// (winStart × rowHeight) then places the window at a position the real rows do not
    /// occupy, so content shifts under the user on a window move. 16 stays as the
    /// last-resort value for the window between first paint and first measurement.
    /// </summary>
    /// <summary>
    /// Maximum DOM scroll height in pixels allowed for virtual row spacers.
    /// When total theoretical height (TotalRows × RowHeight) exceeds this threshold,
    /// the grid scales its spacers so browser element height limits are never exceeded and the last rows
    /// stay reachable: Firefox's is 17.8M CSS px; Blink's and WebKit's is 33.5M device px, so in CSS px it
    /// shrinks with page zoom and the display scale (13.4M at 250%). Scaled scrolling is approximate: the
    /// rendered rows keep their real height while the window moves faster than the content, so the wheel can
    /// pass over rows and a reveal can land beside its row.
    /// Defaults to 6,000,000 px (300,000 rows of 20 px scroll row for row), which holds to an effective zoom
    /// of about 5.5.
    /// </summary>
    [Parameter] public double MaxVirtualScrollHeight { get; set; } = 6_000_000;

    /// <summary>
    /// Ratio between theoretical pixel height (TotalRows × RowHeight) and DOM scroll height.
    /// Returns 1.0 for normal datasets; scales proportionally when total rows exceed the browser safe threshold.
    /// </summary>
    public double GetVirtualScrollRatio(int totalRows)
    {
        if (totalRows <= 0) return 1.0;
        var rowH = _rowHeightPx <= 0 ? 16 : _rowHeightPx;
        var theoretical = totalRows * rowH;
        if (MaxVirtualScrollHeight <= 0 || theoretical <= MaxVirtualScrollHeight)
            return 1.0;
        return theoretical / MaxVirtualScrollHeight;
    }

    /// <summary>
    /// Computes the top spacer height in pixels, applying virtual scroll scaling when total rows exceed the ceiling.
    /// </summary>
    private double GetTopSpacerHeight(int startRowIndex, int totalRows)
    {
        if (startRowIndex <= 0 || totalRows <= 0) return 0;
        var rowH = _rowHeightPx <= 0 ? 16 : _rowHeightPx;
        var ratio = GetVirtualScrollRatio(totalRows);
        if (ratio <= 1.0)
            return startRowIndex * rowH;

        return (startRowIndex / (double)totalRows) * MaxVirtualScrollHeight;
    }

    /// <summary>
    /// Computes the bottom spacer height in pixels, applying virtual scroll scaling when total rows exceed the ceiling.
    /// </summary>
    private double GetBottomSpacerHeight(int endRowIndex, int totalRows)
    {
        if (totalRows <= 0 || endRowIndex >= totalRows) return 0;
        var rowH = _rowHeightPx <= 0 ? 16 : _rowHeightPx;
        var ratio = GetVirtualScrollRatio(totalRows);
        var remaining = Math.Max(0, totalRows - endRowIndex);
        if (ratio <= 1.0)
            return remaining * rowH;

        return (remaining / (double)totalRows) * MaxVirtualScrollHeight;
    }

    /// <summary>
    /// Smoothly scrolls the virtual viewport to the specified row index (0 to TotalRecords - 1).
    /// Transparently scales coordinates when virtual height scaling is active for 1,000,000+ rows.
    /// </summary>
    public async Task ScrollToRowIndexAsync(int rowIndex)
    {
        var total = UsesItemsProvider ? Math.Max(0, _providerTotalCount) : _pageState.TotalRecords;
        if (total <= 0) return;
        rowIndex = Math.Clamp(rowIndex, 0, total - 1);

        var rowH = _rowHeightPx <= 0 ? 16 : _rowHeightPx;
        var ratio = GetVirtualScrollRatio(total);
        var targetTop = ratio > 1.0
            ? Math.Max(0, ((rowIndex - 2) * rowH) / ratio)
            : Math.Max(0, (rowIndex - 2) * rowH);

        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("setGridScrollTop", _scrollElement, targetTop);
        }
        catch (Exception)
        {
            // Best-effort
        }
    }

    private double _rowHeightPx =>
        RowHeight > 0
            ? Math.Max(MinRowHeight, RowHeight)
            : (_measuredRowHeightPx > 0 ? _measuredRowHeightPx : 16);

    /// <summary>
    /// Window the flat row path only where it helps and has a real scroll
    /// viewport: a bounded <see cref="Height"/> (the grid's own
    /// <c>overflow:auto</c> container), no active paging, and no grouping. The
    /// grouped / aggregate / inline-new-row / empty-state paths are never windowed.
    /// Pivot and chart render entirely different bodies, so they are excluded too
    /// (keeps the render branch and the JS registration in lock-step, and avoids a
    /// stale <c>_scrollElement</c>).
    /// </summary>
    /// <summary>Colspan for the two window-spacer rows. Must match the REAL
    /// rendered column count: under table-layout:fixed with a hidden thead the
    /// spacer is the first layout row, and an inflated colspan (the old
    /// hardcoded 999) makes the browser split the table width across that many
    /// phantom columns — every real cell collapses to ~0px wide.</summary>
    private int WindowSpacerColspan =>
        Math.Max(1, IsColumnVirtualizationActive
            ? RenderedColumnSlotCount
            : VisibleColumns.Count()
                + (ShowCheckboxColumn ? 1 : 0)
                + (ShowDetailExpandColumn ? 1 : 0)
                + (ShowRowReorderColumn ? 1 : 0)
                + (ShowRowSelectorHandleColumn ? 1 : 0));

    /// <summary>
    /// The count-based spacer algorithm is exact only when every data item owns
    /// one row with one stable pitch. These features can add rows, change their
    /// height, or let host markup determine it, so local grids fall back to the
    /// ordinary render-all path instead of risking an incorrect scroll extent.
    /// </summary>
    private bool HasDeterministicRowWindowPitch =>
        RowTemplate is null
        && DataLayoutMode == GridDataLayoutMode.Columns
        && AdaptiveMode == GridAdaptiveMode.None
        && !HasDetailTemplate
        && RowHeightSelector is null
        && !AllowRowResizing
        && _runtimeRowHeights.Count == 0
        && !(EditSettingsRef is { Mode: EditMode.Inline } inlineEdit
            && (inlineEdit.AllowEditing || inlineEdit.AllowAdding));

    private bool UseRowWindowing =>
        !IsPagingActive
        && !string.IsNullOrWhiteSpace(Height)
        && (UsesItemsProvider || MeetsRowWindowingThreshold)
        && (UsesItemsProvider
            ? !UsesProviderGrouping
            : !(AllowGrouping && _groupDescriptors.Count > 0))
        && (UsesItemsProvider || HasDeterministicRowWindowPitch)
        && !_pivotMode
        && !(ShowAsChart && ChartValueFields is { Count: > 0 });

    // ── Grouped row windowing ────────────────────────────────────────────
    //
    // The flat path above deliberately excludes grouped grids; before this
    // feature a grouped grid rendered EVERY row (group headers + items +
    // footers), so very large grouped assemblies still lagged. Grouped
    // windowing flattens the grouped tree into a display STREAM of entries
    // (header / item / footer, honoring collapse state), prefix-sums each
    // entry's pixel height (headers are taller than items), and windows over
    // that stream with the same spacer technique as the flat path. The three
    // row emitters are shared with the recursive renderer, so markup is
    // byte-identical either way.

    /// <summary>Master switch for windowing GROUPED grids. On by default;
    /// turn off to restore the render-every-row grouped behavior.</summary>
    [Parameter] public bool EnableGroupedRowWindowing { get; set; } = true;

    private bool UseGroupedRowWindowing =>
        !UsesItemsProvider
        && EnableGroupedRowWindowing
        && !IsPagingActive
        && !string.IsNullOrWhiteSpace(Height)
        && MeetsRowWindowingThreshold
        && AllowGrouping && _groupDescriptors.Count > 0
        && HasDeterministicRowWindowPitch
        && !_pivotMode
        && !(ShowAsChart && ChartValueFields is { Count: > 0 });

    private enum GroupedEntryKind : byte { Header, Item, Footer }

    private readonly struct GroupedDisplayEntry
    {
        public GroupedDisplayEntry(GroupedEntryKind kind, GroupResult<TValue> group, TValue? item, int level, int localIndex)
        {
            Kind = kind; Group = group; Item = item; Level = level; LocalIndex = localIndex;
        }
        public GroupedEntryKind Kind { get; }
        public GroupResult<TValue> Group { get; }
        public TValue? Item { get; }
        public int Level { get; }
        public int LocalIndex { get; }
    }

    /// <summary>Cumulative pixel heights of the grouped display stream —
    /// prefix[i] = top of entry i; prefix[^1] = total content height. Rebuilt
    /// with the stream on every grouped windowed render; read by the scroll
    /// callback to translate scrollTop into an entry index.</summary>
    private double[]? _groupedPrefixPx;
    private int _lastGroupedStreamSignature;

    /// <summary>Pixel top of the active row's stream entry, recorded by the
    /// grouped branch of EnsureWindowedActiveRowVisibleAsync — the reveal path
    /// uses it as its scroll fallback instead of the flat index×rowHeight.</summary>
    private double _groupedActiveEntryTopPx = -1;

    /// <summary>Measured height of a rendered group-header row (differs from the
    /// data-row pitch). 0 until measured; the stream builder falls back to
    /// row height + 8 so the first paint is close, then a one-time measure
    /// corrects it.</summary>
    private double _measuredGroupHeaderPx;

    private List<GroupedDisplayEntry> BuildGroupedDisplayStream()
    {
        var diagnosticsStart = _deferredScrollDiagnosticsActiveToken == 0
            ? 0
            : Stopwatch.GetTimestamp();
        var list = new List<GroupedDisplayEntry>();
        var heights = new List<double>();
        var rowH = _rowHeightPx <= 0 ? 16 : _rowHeightPx;
        var headerH = _measuredGroupHeaderPx > 0 ? _measuredGroupHeaderPx : rowH + 8;
        var footerRowCount = AggregateRows is { Count: > 0 }
            ? AggregateRows.Count(r => r.ShowInGroupFooter)
            : 0;

        void Walk(IEnumerable<GroupResult<TValue>> groups, int level)
        {
            foreach (var g in groups)
            {
                list.Add(new GroupedDisplayEntry(GroupedEntryKind.Header, g, default, level, 0));
                heights.Add(headerH);
                if (g.IsCollapsed)
                    continue;
                var subs = g.SubGroups as ICollection<GroupResult<TValue>> ?? g.SubGroups?.ToList();
                if (subs is { Count: > 0 })
                {
                    Walk(subs, level + 1);
                }
                else if (g.Items != null)
                {
                    var li = 0;
                    foreach (var it in g.Items)
                    {
                        list.Add(new GroupedDisplayEntry(GroupedEntryKind.Item, g, it, level, li++));
                        heights.Add(rowH);
                    }
                }
                if (footerRowCount > 0 && g.Aggregates.Count > 0)
                {
                    list.Add(new GroupedDisplayEntry(GroupedEntryKind.Footer, g, default, level, 0));
                    heights.Add(footerRowCount * rowH);
                }
            }
        }

        Walk(GetPassGroups(), 0);

        var prefix = new double[list.Count + 1];
        for (var i = 0; i < list.Count; i++)
            prefix[i + 1] = prefix[i] + heights[i];
        _groupedPrefixPx = prefix;
        if (diagnosticsStart != 0)
        {
            _deferredScrollGroupedBuildMs = ElapsedMilliseconds(diagnosticsStart);
            _deferredScrollGroupedEntryCount = list.Count;
        }
        return list;
    }

    /// <summary>Grouped twin of PrepareRowWindow: reset the window to the top
    /// when the grouping SHAPE changes (descriptors / collapse set / stream
    /// length), otherwise just clamp. Runs during render; mutates window
    /// fields only.</summary>
    private void PrepareGroupedRowWindow(int streamCount)
    {
        var sig = new HashCode();
        sig.Add(streamCount);
        foreach (var d in _groupDescriptors)
            sig.Add(d.Field);
        sig.Add(_collapsedGroupPaths.Count);
        var signature = sig.ToHashCode();
        if (signature != _lastGroupedStreamSignature)
        {
            _lastGroupedStreamSignature = signature;
            if (_winStart != 0)
            {
                _winStart = 0;
                _pendingWindowScrollReset = true;
            }
        }

        if (_winCount < 1)
            _winCount = 1;
        var maxStart = Math.Max(0, streamCount - _winCount);
        if (_winStart > maxStart)
            _winStart = maxStart;
        if (_winStart < 0)
            _winStart = 0;
    }

    /// <summary>Index of the entry whose top is at or above <paramref name="y"/> —
    /// binary search over the prefix array.</summary>
    private static int GroupedEntryIndexAt(double[] prefix, double y)
    {
        int lo = 0, hi = prefix.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) >> 1;
            if (prefix[mid] <= y) lo = mid; else hi = mid - 1;
        }
        return Math.Min(lo, prefix.Length - 2);
    }

    private RenderFragment RenderGroupedRowsWindowed() => builder =>
    {
        var stream = GetPassGroupedStream();
        PrepareGroupedRowWindow(stream.Count);
        var prefix = _groupedPrefixPx!;
        var total = stream.Count;
        var start = _winStart;
        var end = Math.Min(total, start + _winCount);
        var colspan = Math.Max(1, TotalColumnCount);

        // TOP spacer — pixel height of everything above the window (lattice-painted).
        builder.OpenElement(300, "tr");
        builder.AddAttribute(301, "aria-hidden", "true");
        builder.AddAttribute(302, "class", "fx-grid-window-spacer");
        builder.AddAttribute(303, "data-fx-window-spacer", "top");
        builder.OpenElement(304, "td");
        builder.AddAttribute(305, "colspan", colspan);
        builder.AddAttribute(306, "style", WindowSpacerStyle(prefix[Math.Min(start, total)]));
        builder.CloseElement();
        builder.CloseElement();

        for (var i = start; i < end; i++)
        {
            var e = stream[i];
            switch (e.Kind)
            {
                case GroupedEntryKind.Header:
                    RenderGroupHeaderRow(builder, e.Group, e.Level);
                    break;
                case GroupedEntryKind.Item:
                    RenderGroupedItemRow(builder, e.Item!, e.LocalIndex);
                    break;
                default:
                    RenderGroupFooterRows(builder, e.Group);
                    break;
            }
        }

        // BOTTOM spacer — pixel height of everything below the window.
        builder.OpenElement(310, "tr");
        builder.AddAttribute(311, "aria-hidden", "true");
        builder.AddAttribute(312, "class", "fx-grid-window-spacer");
        builder.AddAttribute(313, "data-fx-window-spacer", "bottom");
        builder.OpenElement(314, "td");
        builder.AddAttribute(315, "colspan", colspan);
        builder.AddAttribute(316, "style", WindowSpacerStyle(prefix[total] - prefix[Math.Min(end, total)]));
        builder.CloseElement();
        builder.CloseElement();
    };

    private bool MeetsRowWindowingThreshold
    {
        get
        {
            if (UsesItemsProvider)
                return true;

            if (MinimumRowsForWindowing <= 0)
                return true;

            var sourceCount = DataSource switch
            {
                ICollection<TValue> collection => collection.Count,
                IReadOnlyCollection<TValue> readOnlyCollection => readOnlyCollection.Count,
                _ => -1
            };

            // Unknown/lazy sources keep the established windowing path. Lists,
            // which cover picker data, can skip it without enumeration.
            return sourceCount < 0 || sourceCount > MinimumRowsForWindowing;
        }
    }

    /// <summary>Inline style for a spacer row's single cell. Besides standing in
    /// for the un-rendered rows' height, the spacer paints an EMPTY-GRID lattice —
    /// row lines every RowHeight px plus a hard stop at every column edge, in the
    /// same border colors the real cells use — so a fast scroll shows the grid
    /// fabric with rows filling in rather than a white void
    /// (VSFlexGrid paints its not-yet-drawn area the same way). Both spacers start
    /// on a row boundary, so the lines coincide exactly with where the real rows
    /// land. (Invariant-formatted so comma-decimal locales don't emit bad CSS.)</summary>
    private string WindowSpacerStyle(double heightPx)
    {
        var h = heightPx < 0 ? 0 : heightPx;
        var style = string.Create(CultureInfo.InvariantCulture,
            $"height:{h}px;padding:0;border:0");
        var rowH = _rowHeightPx;
        if (h <= 0 || rowH < 4)
            return style;

        const string rowLine = "var(--fx-grid-cell-border-color, #dcdcdc)";
        const string colLine = "var(--fx-grid-cell-border-right-color, #dcdcdc)";
        var images = new System.Text.StringBuilder();
        images.Append(string.Create(CultureInfo.InvariantCulture,
            $"repeating-linear-gradient(to bottom,transparent 0,transparent {rowH - 1:0.##}px,{rowLine} {rowH - 1:0.##}px,{rowLine} {rowH:0.##}px)"));

        // Skeleton banding UNDER the lattice lines: a faint alternate-row shade
        // so an outrun window reads as "rows loading", not ruled empty space.
        // rgba over a token'd color so it works on any host background; the
        // fx-grid-core.css shimmer overlay animates on top of this.
        const string band = "var(--fx-grid-skeleton-band, rgba(0, 0, 0, 0.035))";
        images.Append(string.Create(CultureInfo.InvariantCulture,
            $",repeating-linear-gradient(to bottom,transparent 0,transparent {rowH:0.##}px,{band} {rowH:0.##}px,{band} {2 * rowH:0.##}px)"));

        // Column separators: one non-repeating gradient with a 1px stop at each
        // cumulative column edge. Skipped when any width is unknown — row lines
        // alone already read as "grid", not "blank page".
        //
        // Capped by column count on purpose. This style is re-emitted on EVERY window
        // move (the height changes), so on a 50-column grid the per-column stops made
        // it a ~7.6 KB attribute streamed on each scroll step — the paint it was meant
        // to speed up ended up competing with the row render for the same round trip.
        // Wide grids keep the row lines, which carry the "grid fabric" read on their own.
        var stops = new System.Text.StringBuilder();
        double x = 0;
        var columnLineBudget = VisibleColumns.Count() <= 12;
        foreach (var col in columnLineBudget ? VisibleColumns : Enumerable.Empty<GridColumn>())
        {
            var w = GetColumnWidthPx(col);
            if (w <= 0)
            {
                stops.Clear();
                break;
            }
            x += w;
            stops.Append(string.Create(CultureInfo.InvariantCulture,
                $",transparent {x - 1:0.##}px,{colLine} {x - 1:0.##}px,{colLine} {x:0.##}px,transparent {x:0.##}px"));
        }
        if (stops.Length > 0)
            images.Append(",linear-gradient(to right").Append(stops).Append(')');

        return style + ";background-image:" + images;
    }

    /// <summary>
    /// Per-render offset maintenance for the windowed flat path:
    /// <list type="bullet">
    /// <item>Resets <see cref="_winStart"/> to 0 when the rendered list identity
    /// changes (sort / filter / DataSource swap) so a scrolled-down offset is not
    /// carried onto a different — possibly shorter — list.</item>
    /// <item>Clamps <see cref="_winStart"/> so the window never begins past the end
    /// of a shrunken list (belt-and-suspenders with the reset above).</item>
    /// </list>
    /// Runs during render; only mutates view-window fields (never calls
    /// StateHasChanged), matching the existing in-render bookkeeping in
    /// <see cref="PagedData"/>.
    /// </summary>
    private void PrepareRowWindow(IList<TValue> pagedList)
    {
        var signature = ComputeWindowListSignature(pagedList);
        if (signature != _lastWindowListSignature)
        {
            var preserveWindow = ShouldPreserveRowWindowForListChange(pagedList);
            ClearPreserveRowWindowOnNextListChange();

            _lastWindowListSignature = signature;
            if (!preserveWindow && _winStart != 0)
            {
                _winStart = 0;
                // The DOM scroll container keeps its old scrollTop across a Blazor
                // re-render; without pulling it back to the top the first paint of
                // the reset window would land on the bottom spacer (blank). Cleared
                // in OnAfterRenderAsync.
                _pendingWindowScrollReset = true;
            }
        }
        else
        {
            ClearPreserveRowWindowOnNextListChange();
        }

        if (_winCount < 1)
            _winCount = 1;

        var maxStart = Math.Max(0, pagedList.Count - _winCount);
        if (_winStart > maxStart)
            _winStart = maxStart;
        if (_winStart < 0)
            _winStart = 0;
    }

    private void PreserveRowWindowOnNextListChange(TValue? expectedLastItem)
    {
        if (!UseRowWindowing || _winStart == 0)
            return;

        _preserveRowWindowOnNextListChange = true;
        _preserveRowWindowExpectedLastItem = expectedLastItem;
        _hasPreserveRowWindowExpectedLastItem = expectedLastItem is not null;
    }

    private bool ShouldPreserveRowWindowForListChange(IList<TValue> pagedList)
    {
        if (!_preserveRowWindowOnNextListChange)
            return false;

        if (!_hasPreserveRowWindowExpectedLastItem)
            return true;

        return pagedList.Count > 0
            && EqualityComparer<TValue>.Default.Equals(pagedList[^1], _preserveRowWindowExpectedLastItem!);
    }

    private void ClearPreserveRowWindowOnNextListChange()
    {
        _preserveRowWindowOnNextListChange = false;
        _preserveRowWindowExpectedLastItem = default;
        _hasPreserveRowWindowExpectedLastItem = false;
    }

    /// <summary>
    /// Cheap O(1) fingerprint of the rendered list: row count, the active sort
    /// (field + direction), and the first/last item identities. Sorting changes the
    /// endpoints; filtering changes the count and/or endpoints; a DataSource swap
    /// changes all of them — so any of those flips the signature and resets the
    /// window to the top, while a pure scroll (or an in-place cell edit that keeps
    /// count/endpoints) does not.
    /// </summary>
    private int ComputeWindowListSignature(IList<TValue> list)
    {
        var hash = new HashCode();
        hash.Add(list.Count);

        foreach (var kvp in _columnStates)
        {
            if (kvp.Value?.SortDirection is { } dir)
            {
                hash.Add(kvp.Key);
                hash.Add(dir);
            }
        }

        if (list.Count > 0)
        {
            var cmp = EqualityComparer<TValue>.Default;
            var first = list[0];
            var last = list[^1];
            hash.Add(first is null ? 0 : cmp.GetHashCode(first));
            hash.Add(last is null ? 0 : cmp.GetHashCode(last));
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// JS → C# callback from the rAF-throttled scroll reader in grid-control.js.
    /// Translates scrollTop / clientHeight into a new window (first row + count)
    /// and re-renders only when the window actually moved.
    /// </summary>
    [JSInvokable]
    public async Task OnGridWindowScrollAsync(double scrollTop, double clientHeight)
    {
        ArmGridMetricsRetry();
        if (UsesItemsProvider)
        {
            if (await LoadProviderWindowForScrollAsync(scrollTop, clientHeight)
                != ProviderScrollLoadStatus.Loaded)
                return;
            await ApplyDiagnosticWindowScrollDelayAsync();
            await InvokeAsync(StateHasChanged);
            return;
        }

        // The delay models DATA/BUILD cost, so it belongs on the rendered path
        // only. Paying it before the O(1) window math made every guard-band
        // no-op occupy the JS single-flight slot for the full delay — in-band
        // scrolling was hard-capped at ~1/(delay+RTT) Hz for nothing.
        if (!UpdateGridWindow(scrollTop, clientHeight))
            return;
        await ApplyDiagnosticWindowScrollDelayAsync();
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Token-correlated scroll callback used by the boundary-guard prototype.
    /// The original two-argument callback remains intact for source and cached-JS
    /// compatibility; this endpoint adds direction and a DOM acknowledgement.
    /// </summary>
    [JSInvokable]
    public async Task<bool> OnGridWindowScrollWithTokenAsync(
        double scrollTop,
        double clientHeight,
        int scrollDirection,
        long requestToken)
    {
        ArmGridMetricsRetry();
        if (UsesItemsProvider)
        {
            if (await LoadProviderWindowForScrollAsync(
                    scrollTop,
                    clientHeight,
                    scrollDirection: Math.Sign(scrollDirection))
                != ProviderScrollLoadStatus.Loaded)
                return false;

            await ApplyDiagnosticWindowScrollDelayAsync();
            if (requestToken > 0)
                _windowScrollResponseToken = Math.Max(_windowScrollResponseToken + 1, requestToken);
            _authoritativeWindowRenderPending = true;
            await InvokeAsync(StateHasChanged);
            return true;
        }

        // Delay only when this sample actually shifts the window (see the
        // two-argument overload above): a no-op must settle at RTT speed so the
        // single-flight queue keeps draining while the user scrolls in-band.
        if (!UpdateGridWindow(
                scrollTop,
                clientHeight,
                scrollDirection: Math.Sign(scrollDirection)))
            return false;

        await ApplyDiagnosticWindowScrollDelayAsync();
        if (requestToken > 0)
            _windowScrollResponseToken = Math.Max(_windowScrollResponseToken + 1, requestToken);
        _authoritativeWindowRenderPending = true;
        await InvokeAsync(StateHasChanged);
        return true;
    }

    /// <summary>
    /// Liveness recovery for a rendered window whose browser DOM token was not
    /// observed. It always republishes an authoritative token, even when the row
    /// slice already matches the destination. This endpoint is used only by the
    /// bounded client watchdog, never by ordinary wheel sampling.
    /// </summary>
    [JSInvokable]
    public async Task<bool> OnGridWindowScrollRecoveryAsync(
        double scrollTop,
        double clientHeight,
        int scrollDirection,
        long requestToken)
    {
        ArmGridMetricsRetry();
        if (UsesItemsProvider)
        {
            // Recovery must always republish a DOM acknowledgement. It only
            // replaces the painted range when the new provider range succeeds.
            var status = await LoadProviderWindowForScrollAsync(
                scrollTop,
                clientHeight,
                scrollDirection: Math.Sign(scrollDirection),
                forceRecenter: true);
            if (status == ProviderScrollLoadStatus.Failed)
                return false;
            await ApplyDiagnosticWindowScrollDelayAsync();
            if (requestToken > 0)
                _windowScrollResponseToken = Math.Max(_windowScrollResponseToken + 1, requestToken);
            _authoritativeWindowRenderPending = true;
            await InvokeAsync(StateHasChanged);
            return true;
        }

        UpdateGridWindow(
            scrollTop,
            clientHeight,
            scrollDirection: Math.Sign(scrollDirection),
            forceRecenter: true);
        // Recovery always renders, so the delay stays on this path — after the
        // window math, like the ordinary sampling endpoints.
        await ApplyDiagnosticWindowScrollDelayAsync();
        if (requestToken > 0)
            _windowScrollResponseToken = Math.Max(_windowScrollResponseToken + 1, requestToken);
        _authoritativeWindowRenderPending = true;
        await InvokeAsync(StateHasChanged);
        return true;
    }

    /// <summary>
    /// Final position from a ScrollTrack=false proxy-thumb drag. Unlike the
    /// ordinary scroll callback, this always renders: even if the destination
    /// is inside the current overscan window, JS needs a new commit token before
    /// it is allowed to move the real viewport.
    /// </summary>
    [JSInvokable]
    public async Task OnGridDeferredScrollCommitAsync(double scrollTop, double clientHeight, long token)
    {
        var mathStart = Stopwatch.GetTimestamp();
        if (UsesItemsProvider)
        {
            var status = await LoadProviderWindowForScrollAsync(
                scrollTop,
                clientHeight,
                deferredCommit: true);
            _deferredScrollWindowMathMs = ElapsedMilliseconds(mathStart);
            if (status == ProviderScrollLoadStatus.Failed)
                return;
        }
        else
        {
            UpdateGridWindow(scrollTop, clientHeight, deferredCommit: true);
            _deferredScrollWindowMathMs = ElapsedMilliseconds(mathStart);
        }
        // A proxy-thumb commit always renders; delay after the math so the
        // diagnostics keep timing the window math alone.
        await ApplyDiagnosticWindowScrollDelayAsync();
        _deferredScrollCommitTop = Math.Max(0, scrollTop);
        _deferredScrollCommitToken = Math.Max(_deferredScrollCommitToken + 1, token);
        _deferredScrollDiagnosticsPendingToken = _deferredScrollCommitToken;
        _deferredScrollRenderRequestedTimestamp = Stopwatch.GetTimestamp();
        _authoritativeWindowRenderPending = true;
        await InvokeAsync(StateHasChanged);
    }

    private Task ApplyDiagnosticWindowScrollDelayAsync()
    {
        var delay = Math.Clamp(DiagnosticWindowScrollDelayMs, 0, 5_000);
        return delay == 0 ? Task.CompletedTask : Task.Delay(delay);
    }

    private static double ElapsedMilliseconds(long startTimestamp) =>
        (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;

    /// <summary>Updates the flat or grouped row-window state without rendering.</summary>
    private bool UpdateGridWindow(
        double scrollTop,
        double clientHeight,
        bool deferredCommit = false,
        int scrollDirection = 0,
        bool forceRecenter = false)
    {
        _lastWindowScrollTop = scrollTop;
        _lastWindowClientHeight = clientHeight;

        var overscanRows = deferredCommit
            ? DeferredScrollReleaseOverscanRows
            : EffectiveWindowOverscanRows;
        var beforeRows = overscanRows;
        var afterRows = overscanRows;
        if (!deferredCommit && !forceRecenter && scrollDirection != 0)
        {
            // Keep the exact same total row count as symmetric overscan, but put
            // most of it in front of wheel/trackpad travel. At the defaults this
            // is 20 rows behind and 100 ahead (reversed when travelling upward).
            var totalOverscan = overscanRows * 2;
            var trailingRows = Math.Clamp(WindowRefreshGuardRows, 0, totalOverscan);
            var leadingRows = totalOverscan - trailingRows;
            beforeRows = scrollDirection > 0 ? trailingRows : leadingRows;
            afterRows = scrollDirection > 0 ? leadingRows : trailingRows;
        }
        // Grouped windowing: entries have MIXED heights (headers taller than
        // items), so scrollTop maps to an entry index through the prefix-summed
        // pixel array rather than a division.
        if (UseGroupedRowWindowing)
        {
            var prefixArr = _groupedPrefixPx;
            if (prefixArr is not { Length: > 1 })
                return false;

            var entryCount = prefixArr.Length - 1;
            var firstEntry = GroupedEntryIndexAt(prefixArr, scrollTop);
            var lastEntryExclusive = Math.Min(entryCount, GroupedEntryIndexAt(prefixArr, scrollTop + clientHeight) + 1);
            var visibleEntries = Math.Max(1, lastEntryExclusive - firstEntry);
            var newGroupedCount = visibleEntries + beforeRows + afterRows;
            var groupedEnd = _winStart + _winCount;
            var nearStart = firstEntry < _winStart + WindowRefreshGuardRows;
            var nearEnd = lastEntryExclusive > groupedEnd - WindowRefreshGuardRows;

            if (!forceRecenter && _winCount == newGroupedCount && !nearStart && !nearEnd)
                return false;

            var newGroupedStart = Math.Max(0, firstEntry - beforeRows);
            if (forceRecenter && scrollDirection != 0)
            {
                var maxGroupedStart = Math.Max(0, entryCount - newGroupedCount);
                // Recovery is a progress nudge, not a full recenter around the
                // requested row. Limit churn to the same small continuation the
                // browser retains, especially for wide production grids.
                newGroupedStart = Math.Clamp(
                    _winStart + Math.Sign(scrollDirection) * BoundaryRecoveryStepRows,
                    0,
                    maxGroupedStart);
            }
            if (newGroupedStart != _winStart || newGroupedCount != _winCount)
            {
                _winStart = newGroupedStart;
                _winCount = newGroupedCount;
                return true;
            }
            return false;
        }

        if (!UseRowWindowing && !UsesItemsProvider)
            return false;

        var rowH = _rowHeightPx <= 0 ? 16 : _rowHeightPx;
        var totalRows = UsesItemsProvider ? Math.Max(0, _providerTotalCount) : _pageState.TotalRecords;
        var ratio = GetVirtualScrollRatio(totalRows);
        var effectiveScrollTop = ratio > 1.0 ? scrollTop * ratio : scrollTop;

        var visible = (int)Math.Ceiling(clientHeight / rowH);
        if (visible < 1)
            visible = 1;

        var firstVisible = Math.Max(0, (int)Math.Floor(effectiveScrollTop / rowH));
        var lastVisibleExclusive = firstVisible + visible;
        var newCount = visible + beforeRows + afterRows;
        var currentEnd = _winStart + _winCount;
        var nearWindowStart = firstVisible < _winStart + WindowRefreshGuardRows;
        var nearWindowEnd = lastVisibleExclusive > currentEnd - WindowRefreshGuardRows;

        if (!forceRecenter && _winCount == newCount && !nearWindowStart && !nearWindowEnd)
            return false;

        var newStart = Math.Max(0, firstVisible - beforeRows);
        if (forceRecenter && scrollDirection != 0)
        {
            // PagedData established this count on the authoritative render.
            // Reuse it here so a recovery does not re-enumerate/re-sort a wide,
            // fully materialized production grid before it can unstick itself.
            var maxStart = Math.Max(0, totalRows - newCount);
            // Move only a bounded continuation. Recentring directly on the
            // requested row can replace 60+ rows at once and recreate the very
            // render stall this recovery is intended to escape.
            newStart = Math.Clamp(
                _winStart + Math.Sign(scrollDirection) * BoundaryRecoveryStepRows,
                0,
                maxStart);
        }
        if (newStart != _winStart || newCount != _winCount)
        {
            _winStart = newStart;
            _winCount = newCount;
            return true;
        }

        return false;
    }

    // ── Grouped Data ─────────────────────────────────────────────────────

    private IEnumerable<GroupResult<TValue>> GroupedData
    {
        get
        {
            if (_groupDescriptors.Count == 0)
                return Enumerable.Empty<GroupResult<TValue>>();

            var data = SortedData.ToList();
            _pageState.TotalRecords = data.Count;
            return BuildGroups(data, 0, "");
        }
    }

    /// <summary>A numeric column with many distinct values makes one group per value —
    /// unusable at scale. Past 100 distinct values the groups become RANGES instead,
    /// with "nice" 1/2/5-magnitude bounds derived from the column's min and max.
    /// Returns null (per-value grouping) for non-numeric columns or small value sets.</summary>
    private Func<TValue, string>? BuildNumericBucketSelector(IEnumerable<TValue> data, string field)
    {
        var distinct = new HashSet<double>();
        var min = double.MaxValue;
        var max = double.MinValue;
        var hasValues = false;

        foreach (var item in data)
        {
            var raw = GetPropertyValue(item, field);
            if (raw == null || raw is DBNull)
                continue;
            if (raw is string || raw is bool || raw is DateTime)
                return null;
            double d;
            try { d = Convert.ToDouble(raw, CultureInfo.InvariantCulture); }
            catch { return null; }

            hasValues = true;
            if (d < min) min = d;
            if (d > max) max = d;
            if (distinct.Count <= 100)
                distinct.Add(d);
        }
        if (!hasValues || distinct.Count <= 100)
            return null;

        var span = max - min;
        if (span <= 0)
            return null;

        const int targetBuckets = 12;
        var rawStep = span / targetBuckets;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(rawStep)));
        var normalized = rawStep / magnitude;
        var nice = normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 5 ? 5 : 10;
        var step = nice * magnitude;
        var start = Math.Floor(min / step) * step;

        string Label(int idx)
        {
            var lo = start + idx * step;
            var hi = lo + step;
            return $"{lo.ToString("0.###", CultureInfo.CurrentCulture)} - {hi.ToString("0.###", CultureInfo.CurrentCulture)}";
        }

        return item =>
        {
            var raw = GetPropertyValue(item, field);
            if (raw == null || raw is DBNull)
                return "(empty)";
            var d = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
            var idx = (int)Math.Floor((d - start) / step);
            if (idx < 0) idx = 0;
            var maxIdx = (int)Math.Floor((max - start) / step);
            if (idx > maxIdx) idx = maxIdx;
            return Label(idx);
        };
    }

    private IEnumerable<GroupResult<TValue>> BuildGroups(IEnumerable<TValue> data, int level, string parentPath)
    {
        if (level >= _groupDescriptors.Count)
            return Enumerable.Empty<GroupResult<TValue>>();

        var gd = _groupDescriptors[level];
        // The group KEY stays a string (it names the header and the expand-state path),
        // but ordering below uses the raw typed value so numeric fields sort 39 < 1000
        // instead of alphabetically.
        var groupSortValues = new Dictionary<string, object?>(StringComparer.Ordinal);
        var bucketSelector = BuildNumericBucketSelector(data, gd.Field);
        var groups = data
            .GroupBy(item => bucketSelector != null
                ? bucketSelector(item)
                : GetPropertyValue(item, gd.Field)?.ToString() ?? "(empty)")
            .Select(g =>
            {
                var allItems = g.ToList();
                var groupPath = string.IsNullOrEmpty(parentPath)
                    ? $"{gd.Field}:{g.Key}"
                    : $"{parentPath}/{gd.Field}:{g.Key}";
                groupSortValues[groupPath] = GetPropertyValue(allItems[0], gd.Field);
                var group = new GroupResult<TValue>
                {
                    Field = gd.Field,
                    HeaderText = gd.HeaderText,
                    Key = g.Key,
                    DisplayText = ResolveGroupHeaderText(gd.Field, g.Key, allItems),
                    GroupPath = groupPath,
                    Count = allItems.Count,
                    Items = level == _groupDescriptors.Count - 1 ? allItems : Enumerable.Empty<TValue>(),
                    SubGroups = level < _groupDescriptors.Count - 1
                        ? BuildGroups(allItems, level + 1, groupPath)
                        : Enumerable.Empty<GroupResult<TValue>>()
                };

                // Compute aggregates for this group across all its items (including sub-groups)
                if (AggregateRows is { Count: > 0 })
                {
                    group.Aggregates = ComputeAggregates(allItems);
                }

                return group;
            })
            .ToList();

        groups = GetGroupSortDirection(gd.Field) == SortDirection.Descending
            ? groups.OrderByDescending(group => groupSortValues.GetValueOrDefault(group.GroupPath), GridSortKeyComparer.Instance).ToList()
            : groups.OrderBy(group => groupSortValues.GetValueOrDefault(group.GroupPath), GridSortKeyComparer.Instance).ToList();

        if (_expandAllGroups)
        {
            ApplyGroupCollapseState(groups, collapsed: false);
        }

        if (_allGroupsCollapsed)
        {
            ApplyGroupCollapseState(groups, collapsed: true);
        }
        else if (!_expandAllGroups)
        {
            foreach (var group in groups)
                group.IsCollapsed = _collapsedGroupPaths.Contains(group.GroupPath);
        }

        // NOTE: We deliberately do NOT reset _expandAllGroups / _allGroupsCollapsed
        // here. Doing so caused two bugs:
        //
        //  1. DefaultGroupsCollapsed appeared to do nothing — OnParametersSet sets
        //     _allGroupsCollapsed=true, but the FIRST BuildGroups runs against the
        //     not-yet-loaded data (empty), so ApplyGroupCollapseState has no groups
        //     to mark, _collapsedGroupPaths stays empty, and the reset then wipes
        //     the flag. When data finally arrived, both the flag and the path set
        //     were empty → groups rendered expanded.
        //
        //  2. The toggle button in the group drop area read _allGroupsCollapsed to
        //     decide its icon and toggle branch. With the flag wiped every render,
        //     it always saw "false" and always took the "collapse" branch — so the
        //     toolbar Collapse All click stuck and expand-all became unreachable.
        //
        // Individual toggles (ToggleGroupCollapse) clear the bulk flags themselves
        // when the user expands/collapses a single group, so the flags are now
        // managed exclusively by the explicit user actions and the lifecycle.
        return groups;
    }

    private SortDirection GetGroupSortDirection(string field)
    {
        return _columnStates.TryGetValue(field, out var state) && state.SortDirection == SortDirection.Descending
            ? SortDirection.Descending
            : SortDirection.Ascending;
    }

    private string ResolveGroupHeaderText(string field, string key, IReadOnlyList<TValue> items)
    {
        if (GroupHeaderTextSelector == null)
            return key;

        var displayText = GroupHeaderTextSelector(field, key, items);
        return string.IsNullOrWhiteSpace(displayText) ? key : displayText;
    }

    /// <summary>
    /// Compute aggregate values for a list of items based on AggregateRows config.
    /// </summary>
    private Dictionary<string, object?> ComputeAggregates(IEnumerable<TValue> items)
    {
        var result = new Dictionary<string, object?>();
        if (AggregateRows == null) return result;

        var itemsList = items.ToList();
        if (itemsList.Count == 0) return result;

        foreach (var aggRow in AggregateRows)
        {
            foreach (var aggCol in aggRow.Columns)
            {
                var key = $"{aggCol.Field}_{aggCol.Type}";
                if (result.ContainsKey(key)) continue;

                var values = itemsList
                    .Select(item => GetPropertyValue(item, aggCol.Field))
                    .Where(v => v != null)
                    .Select(v =>
                    {
                        if (v is double d) return d;
                        if (v is int i) return (double)i;
                        if (v is decimal dec) return (double)dec;
                        if (v is float f) return (double)f;
                        if (v is long l) return (double)l;
                        if (double.TryParse(v?.ToString(), System.Globalization.NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)) return parsed;
                        return (double?)null;
                    })
                    .Where(v => v.HasValue)
                    .Select(v => v!.Value)
                    .ToList();

                if (values.Count == 0)
                {
                    result[key] = null;
                    continue;
                }

                double computed = aggCol.Type switch
                {
                    AggregateType.Sum => values.Sum(),
                    AggregateType.Average => values.Average(),
                    AggregateType.Count => values.Count,
                    AggregateType.Min => values.Min(),
                    AggregateType.Max => values.Max(),
                    _ => 0
                };

                result[key] = computed;
            }
        }

        return result;
    }

    /// <summary>
    /// Format an aggregate value using the column's format and template.
    /// </summary>
    internal string FormatAggregateValue(AggregateColumn aggCol, object? value, string? templateOverride = null)
    {
        if (value == null) return "";

        string formatted;
        if (!string.IsNullOrEmpty(aggCol.Format) && value is IFormattable formattable)
            formatted = formattable.ToString(aggCol.Format, CultureInfo.CurrentCulture);
        else
            formatted = value.ToString() ?? "";

        var template = templateOverride ?? aggCol.FooterTemplate ?? "{value}";
        var text = template.Replace("{value}", formatted);
        text = text.Replace("Grand Total:", "", StringComparison.OrdinalIgnoreCase)
                   .Replace("Sub Total:", "", StringComparison.OrdinalIgnoreCase)
                   .Replace("Total:", "", StringComparison.OrdinalIgnoreCase)
                   .Trim();
        return text;
    }

    /// <summary>
    /// Toggle expand/collapse all groups.
    /// </summary>
    public void ToggleExpandCollapseAll()
    {
        if (UsesProviderGrouping)
        {
            var shouldExpand = _providerRootGroups.Count > 0
                && _providerRootGroups.All(group => group.IsCollapsed);
            _expandAllGroups = shouldExpand;
            _allGroupsCollapsed = !shouldExpand;
            ApplyGroupCollapseState(_providerRootGroups, collapsed: !shouldExpand);
            if (shouldExpand)
                _ = ExpandAllProviderGroupsAsync(_providerRootGroups);
            StateHasChanged();
            _ = NotifyGridStateChangedAsync(GridStateChangeKind.Expansion);
            return;
        }

        if (_allGroupsCollapsed)
        {
            _expandAllGroups = true;
            _allGroupsCollapsed = false;
            _collapsedGroupPaths.Clear();
        }
        else
        {
            _expandAllGroups = false;
            _allGroupsCollapsed = true;
        }
        StateHasChanged();
        _ = NotifyGridStateChangedAsync(GridStateChangeKind.Expansion);
    }

    public async Task CollapseAllGroupAsync()
    {
        _allGroupsCollapsed = true;
        _expandAllGroups = false;
        if (UsesProviderGrouping)
            ApplyGroupCollapseState(_providerRootGroups, collapsed: true);
        await InvokeAsync(StateHasChanged);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Expansion);
    }

    // ── Lifecycle ────────────────────────────────────────────────────────

    protected override void OnInitialized()
    {
        _pageState.PageSize = ResolvedPageSize;
        _lastHostResolvedPageSize = ResolvedPageSize;

        // Apply initial group columns
        if (GroupColumns is { Count: > 0 })
        {
            foreach (var colField in GroupColumns)
            {
                if (!_groupDescriptors.Any(g => g.Field == colField))
                {
                    var col = VisibleColumns.FirstOrDefault(c => c.Field == colField);
                    _groupDescriptors.Add(new GroupDescriptor
                    {
                        Field = colField,
                        HeaderText = col?.DisplayHeader ?? colField
                    });
                }
            }
            _lastSyncedGroupColumns = GroupColumns;
        }

        _popupFocusClaimed = PopupFocusScope?.TryClaim(TakePopupKeyboardFocusAsync) == true;
    }

    // Tracks the GroupColumns reference we last synced into _groupDescriptors
    // so the existing OnParametersSet can detect a fresh list (host reloaded
    // its layout) without confusing it with the stable reference held during
    // a session.
    private List<string>? _lastSyncedGroupColumns;

    private void SyncGroupDescriptorCaptions()
    {
        if (_groupDescriptors.Count == 0)
            return;

        var columns = Columns;
        foreach (var descriptor in _groupDescriptors)
        {
            var column = columns.FirstOrDefault(c =>
                string.Equals(c.Field, descriptor.Field, StringComparison.OrdinalIgnoreCase));
            if (column != null)
                descriptor.HeaderText = HeaderColumnDisplay(column);
        }
    }

    private void SyncGroupDescriptorsFromParameter()
    {
        // Re-sync _groupDescriptors when the host swaps in a new GroupColumns
        // list (e.g. FAssembly's LoadItemsGridLayoutAsync rebuilds it from the
        // freshly-loaded dict after a Pricing Community / Show Pricing change).
        // Without this, _groupDescriptors keeps its stale state from before the
        // reload and the saved grouping silently disappears even though the
        // database had it persisted correctly. Reference-equality check skips
        // the sync during a normal session — drag-to-group mutates
        // _groupDescriptors locally and the host doesn't reassign GroupColumns
        // until the next reload, so the reference stays the same and we don't
        // clobber the user's in-progress changes.
        if (ReferenceEquals(GroupColumns, _lastSyncedGroupColumns)) return;
        _lastSyncedGroupColumns = GroupColumns;

        var desired = GroupColumns ?? new List<string>();
        var currentFields = _groupDescriptors
            .Select(g => g.Field)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var desiredFields = desired.ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (desiredFields.SetEquals(currentFields)) return;

        _groupDescriptors.Clear();
        foreach (var colField in desired)
        {
            var col = VisibleColumns.FirstOrDefault(c => c.Field == colField)
                ?? Columns.FirstOrDefault(c => c.Field == colField);
            _groupDescriptors.Add(new GroupDescriptor
            {
                Field = colField,
                HeaderText = col?.DisplayHeader ?? colField
            });
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // EndUpdateAsync completion: the queued column flush (and any follow-up
        // wave renders it triggered) have all executed once the queue latch is
        // clear — the batch that painted the final column set is on the wire.
        if (_columnUpdateFlushTcs != null && _columnUpdateDepth == 0 && !_columnsChangedRenderQueued)
        {
            _pendingColumnOrder = null;
            var flushTcs = _columnUpdateFlushTcs;
            _columnUpdateFlushTcs = null;
            flushTcs.TrySetResult();
        }

        // Provider loading starts only after ChildContent registered its columns,
        // so the first request includes the complete searchable field set.
        await EnsureItemsProviderLoadedAsync();

        // Put the caret in the Choose Columns list as soon as it opens, so Up/Down drive the
        // dialog straight away instead of falling through to the grid behind it.
        if (_focusChooseColumnsList && _showChooseColumnsDialog)
        {
            _focusChooseColumnsList = false;
            try { await _chooseColumnsListRef.FocusAsync(); } catch { }
        }

        // Keep the highlighted row visible as the user arrows through the list. Focusing the row
        // makes the browser scroll it into view on BOTH edges — the manual "is it below the
        // bottom?" maths that only ever handles scrolling DOWN is what left an upward move
        // tucked under the top of the box.
        if (_scrollChooseColumnsSelectionIntoView && _showChooseColumnsDialog)
        {
            _scrollChooseColumnsSelectionIntoView = false;
            if (!string.IsNullOrEmpty(_chooseColumnsSelectedField)
                && _chooseColumnsRowRefs.TryGetValue(_chooseColumnsSelectedField, out var rowRef))
            {
                try { await rowRef.FocusAsync(); } catch { }
            }
        }

        if (AutoFocusFirstCell && _autoFocusFirstCellAttempts < 3
            && PagedData.Any() && VisibleColumns.Any())
        {
            _autoFocusFirstCellAttempts++;
            if (!_activeCell.HasValue)
                await SelectCellAsync((0, 0));
            await FocusGridHostAsync();
        }

        // Keep the open menu inside the viewport on every render — the inline
        // Insert-a-column submenu grows it after open — then focus it so
        // keyboard navigation is ready without preselecting a command.
        if (_showHeaderContextMenu || _showCellContextMenu)
        {
            var menu = _showHeaderContextMenu ? _headerMenuElement : _cellMenuElement;
            await ClampMenuIntoViewportAsync(menu);
            if (_focusMenuPending)
            {
                _focusMenuPending = false;
                await FocusMenuItemAsync(menu, "menu");
            }
        }

        // Re-apply initial group columns now that columns are loaded. Redraw
        // only when a group descriptor was actually added — the unconditional
        // first-render StateHasChanged shipped a no-op batch for every grid.
        if (firstRender && GroupColumns is { Count: > 0 } && _groupDescriptors.Count == 0)
        {
            var groupsApplied = false;
            foreach (var colField in GroupColumns)
            {
                var col = VisibleColumns.FirstOrDefault(c => c.Field == colField);
                if (col != null && !_groupDescriptors.Any(g => g.Field == colField))
                {
                    _groupDescriptors.Add(new GroupDescriptor
                    {
                        Field = colField,
                        HeaderText = col.DisplayHeader
                    });
                    groupsApplied = true;
                }
            }
            if (groupsApplied)
                StateHasChanged();
        }

        // The initial selection's active cell is seeded BEFORE any first-render focus
        // can be issued: the focus event reaches HandleHostFocusSeed ahead of the
        // interop result, and its guard is the active cell.
        ApplyPendingInitialSelectionCell();

        // First render: one import and one initializeGridHost round trip carry every
        // standing listener, the geometry read, the window reader (sized from that
        // read inside the same call) and the pending initial reveal/focus. On Blazor
        // Server each dependent interop call costs a network round trip, and render
        // passes that overlap here would otherwise each issue the whole set again.
        var interopInit = _gridInteropInit ??= InitializeGridInteropAsync();
        if (!await interopInit && ReferenceEquals(_gridInteropInit, interopInit))
            _gridInteropInit = null;

        // Incremental paths. Every hook early-outs on its own flag, so after a
        // completed initialization this only reaches the browser for a registration
        // that failed, a measurement a data reload cleared, or a binding that follows
        // runtime state (filter popup, column window).
        if (_gridJsModule != null)
        {
            await Task.WhenAll(
                EnsureGridKeyboardTrapRegisteredAsync(),
                EnsureInstantSelectionFeedbackRegisteredAsync(),
                EnsureGridScrollSyncRegisteredAsync(),
                EnsureHeaderDragPreviewRegisteredAsync(),
                EnsureRowDragSelectionAutoScrollRegisteredAsync(),
                EnsureScrollbarActivityRegisteredAsync(),
                EnsureFilterPopupDragRegisteredAsync(),
                EnsureGridMetricsMeasuredAsync(),
                EnsureActiveCellScrollSyncRegisteredAsync(),
                EnsureClientNavigationPreviewRegisteredAsync(),
                EnsureGridColumnWindowRegisteredAsync());
        }

        // Incremental reader registration and rebind. Runs after the hooks above so
        // a pitch adopted by EnsureGridMetricsMeasuredAsync on this pass is what the
        // rebind check compares; the first-render registration is inside
        // InitializeGridInteropAsync, which re-syncs the window itself when the
        // pitch it adopts differs from the one its initial sync used.
        await EnsureGridWindowScrollRegisteredAsync();

        // Once columns have rendered for the first time after a new
        // PersistenceKey is supplied, pull the saved settings.
        if (!string.IsNullOrEmpty(PersistenceKey)
            && PersistenceKey != _gridSettingsLoadedKey
            && (_columnsContainer != null || AutoGenerateColumns)
            && Columns.Count > 0
            && GridSettingsStore != null)
        {
            _gridSettingsLoadedKey = PersistenceKey;
            await LoadGridSettingsAsync();
        }
        // After every render: if the host swapped in a new column list (e.g.
        // FAssembly bumped ItemsGridLayoutVersion after a Pricing Community
        // change), re-apply our cached settings so user customizations don't
        // get lost mid-session.
        else if (_gridSettingsLoaded)
        {
            ReapplyAfterRebuildIfNeeded();
        }

        if (_autoWidthPending && _columnUpdateDepth == 0)
        {
            _autoWidthPending = false;
            if (EnsureAutoColumnWidths())
                StateHasChanged();
        }

        await SyncPageWidthAfterRenderAsync();
        await SyncBestFitOnLoadAfterRenderAsync();

        // Drag-selection preview handoff: the client-painted preview is
        // removed only AFTER the authoritative selection render has been
        // applied, so there is never an unselected flash between them.
        if (_dragPreviewClearPending)
        {
            _dragPreviewClearPending = false;
            await ClearDragPreviewAsync();
        }

        await EnsureTrailingNewRowIfNeededAsync();

        // Batch-edit focus handling — fires once per batch-edit start after
        // the input has actually been laid into the DOM. Without this,
        // single-click editing can show an input while focus remains on the
        // grid/cell, so typed characters are not rendered in the editor.
        await ApplyPendingBatchEditFocusAsync();

        if (_pendingActiveCellScrollIntoView)
        {
            _pendingActiveCellScrollIntoView = false;
            // Never yank the viewport while a drag-selection is in progress:
            // the active cell is still the OLD position until release, and
            // scrolling to it mid-drag throws the user back to the previous
            // selection.
            if (!_isDragSelecting && !_isCellDragSelecting && !_cellDragAnchor.HasValue)
            {
                _pendingWindowScrollReset = false;
                await EnsureActiveCellVisibleAsync();
            }
        }

        await ResetInitialGridScrollIfNeededAsync(firstRender);
        await ApplyPendingWindowScrollResetAsync();
        await EnsurePendingFirstRowSelectionAsync();
        ApplyPendingInitialSelectionCell();
        await ApplyPendingRowRevealAsync();
        await CompleteInitialSelectionAsync();
        await RestoreFilterPopupFocusAsync();

        if (_popupFocusClaimed && !_popupFocusApplied && PopupFocusScope?.HostFocusPassRan == true)
            await TakePopupKeyboardFocusAsync(_popupFocusTakeDomFocus);
    }

    /// <summary>
    /// Measure the grid's real geometry once it has rows in the DOM: the row pitch,
    /// the sticky header's height and the scrollport height. Also publishes the header
    /// height into CSS as <c>--fx-grid-header-h</c> so <c>scroll-padding-top</c> keeps
    /// the browser's own scroll-into-view clear of the header.
    ///
    /// Succeeds at most once per grid. A read that finds no row pitch (fewer than two
    /// rows, or a host whose layout is not settled) is retried only after the row set
    /// changes, a data-source change or host refresh, or live scroll geometry — see
    /// <see cref="_gridMetricsAttemptSignature"/> — never on every render.
    /// <see cref="ClearSelectionIfDataSourceChanged"/> clears the flag so a data
    /// reload re-measures.
    /// </summary>
    private async Task EnsureGridMetricsMeasuredAsync()
    {
        if (_gridMetricsMeasured)
            return;

        var attemptSignature = ComputeGridMetricsAttemptSignature();
        if (_gridMetricsAttemptSignature == attemptSignature)
            return;

        try
        {
            var module = _gridJsModule ??= await ImportGridJsModuleAsync();

            var resetGeneration = _gridMetricsResetGeneration;
            _gridMetricsRetryArmed = false;
            var metrics = await module.InvokeAsync<GridMetrics?>(
                "measureGridMetrics", _gridHostElement);

            if (metrics is null)
                return;

            AdoptGridMetricsRead(metrics, attemptSignature, resetGeneration);

            // Grouped windowing sizes header entries from a real measurement; the
            // one-time correction re-renders so the spacer math snaps exact.
            if (UseGroupedRowWindowing && _measuredGroupHeaderPx <= 0)
            {
                ApplyMeasuredGroupHeaderHeight(await module.InvokeAsync<double>(
                    "measureGridGroupHeaderHeight", _scrollElement));
            }
        }
        catch (Exception)
        {
            // Best-effort. Every consumer falls back to its previous constant, so a
            // failed measurement costs accuracy, never correctness.
        }
    }

    /// <summary>
    /// The one rule for a read that came back from the browser. A reset that landed
    /// while the read was in flight (data-source change, host refresh) owns the next
    /// measurement: the read describes the previous rows and is neither adopted nor
    /// recorded. Otherwise the read is adopted, and when it found no row pitch its
    /// attempt is recorded under the signature captured BEFORE the read — unless a
    /// retry was armed in flight, which the record would silently cancel.
    /// </summary>
    private void AdoptGridMetricsRead(GridMetrics metrics, int attemptSignature, int resetGeneration)
    {
        if (resetGeneration != _gridMetricsResetGeneration)
            return;

        if (!ApplyGridMetrics(metrics) && !_gridMetricsRetryArmed)
            _gridMetricsAttemptSignature = attemptSignature;
    }

    /// <summary>Adopts a <c>measureGridMetrics</c> read. The header and scrollport
    /// heights are taken from any read; the row pitch (and the measured flag) only when
    /// at least two rows were laid out. Returns whether the pitch was adopted.</summary>
    private bool ApplyGridMetrics(GridMetrics metrics)
    {
        _measuredHeaderPx = metrics.HeaderPx;
        _measuredViewportPx = metrics.ViewportPx;

        if (metrics.RowPx <= 0)
            return false;

        _measuredRowHeightPx = metrics.RowPx;
        _gridMetricsMeasured = true;
        _gridMetricsAttemptSignature = null;
        return true;
    }

    private void ApplyMeasuredGroupHeaderHeight(double headerRowPx)
    {
        if (headerRowPx <= 0)
            return;

        _measuredGroupHeaderPx = headerRowPx;
        StateHasChanged();
    }

    /// <summary>What the rows in the DOM depend on: a differing value means a new
    /// read can find what the last one did not.</summary>
    private int ComputeGridMetricsAttemptSignature()
        => HashCode.Combine(
            HasAnyData,
            GetCurrentDataSourceCount(),
            _lastWindowListSignature,
            _winStart,
            _winCount);

    /// <summary>The scroll reader reported live viewport geometry, so a read that found
    /// no row pitch may now succeed; the next render is allowed to retry it.</summary>
    private void ArmGridMetricsRetry()
    {
        if (_gridMetricsMeasured)
            return;

        _gridMetricsAttemptSignature = null;
        _gridMetricsRetryArmed = true;
    }

    /// <summary>DOM geometry returned by <c>measureGridMetrics</c> in grid-control.js.</summary>
    private sealed record GridMetrics(double HeaderPx, double RowPx, double ViewportPx);

    /// <summary>What <c>initializeGridHost</c> in grid-control.js did in its single
    /// round trip. <c>Initialized</c> is false when the host element was not in the
    /// DOM, in which case none of the requested steps ran. A null <c>Metrics</c> means
    /// the host had no settled layout (nothing was attempted; the next render retries);
    /// zeros mean a settled layout with no row pitch yet.</summary>
    private sealed record GridHostInitResult(
        bool Initialized,
        GridMetrics? Metrics,
        double GroupHeaderPx,
        bool WindowRegistered,
        bool Revealed,
        bool Focused);

    /// <summary>
    /// First-render host initialization in ONE interop round trip. Each step is the
    /// export the incremental <c>Ensure*</c> methods call on their own, requested here
    /// only while its flag is still clear, and the flags are set from the result so
    /// those methods early-out afterwards. Ordering the steps inside the browser is
    /// what removes the dependent waits: the reveal lands before the window reader is
    /// registered (its initial sync then reads the revealed scrollTop instead of
    /// pulling a pre-positioned window back to the top), the reader is registered
    /// with the row pitch measured a moment earlier, and focus follows the reveal, so
    /// <see cref="ApplyPendingRowRevealAsync"/> and
    /// <see cref="CompleteInitialSelectionAsync"/> have nothing left to send.
    /// Re-armed by <see cref="ArmGridInteropInit"/> for new data-dependent steps.
    /// Returns false when nothing ran, so the caller can arm a retry.
    /// </summary>
    private async Task<bool> InitializeGridInteropAsync()
    {
        var module = await GetGridJsModuleAsync();
        if (module == null)
            return false;

        var keyboardTrap = !_gridKeyboardTrapRegistered;
        var instantSelection = !_instantFeedbackRegistered && AllowSelection;
        var scrollSync = !_gridScrollSyncRegistered;
        var headerDragPreview = !_headerDragPreviewRegistered;
        var rowDragAutoScroll = !_rowDragSelectionAutoScrollRegistered;
        var scrollbarActivity = !_scrollbarActivityRegistered;
        var activeCellScrollSync = !_activeCellScrollSyncRegistered;
        var clientNavigation = !_clientNavPreviewRegistered && UseClientNavigationPreview;
        var measure = !_gridMetricsMeasured;
        var measureGroupHeader = UseGroupedRowWindowing && _measuredGroupHeaderPx <= 0;
        var registerWindow = !_windowScrollRegistered && (UseRowWindowing || UseGroupedRowWindowing);
        var windowConfig = GetWindowScrollConfig();
        // Grouped windowing resolves the reveal against the grouped stream first
        // (see ApplyPendingRowRevealAsync), so it keeps the server-side path.
        var revealRowIndex = _pendingRowRevealIndex.HasValue && !UseGroupedRowWindowing
            ? _pendingRowRevealIndex.Value
            : -1;
        var revealToken = _pendingRowRevealToken;
        // Focus is delegated only together with the reveal (or when none is pending):
        // a reveal kept on the server side lands after this call, and focus must
        // follow it, as CompleteInitialSelectionAsync orders them.
        var focus = _pendingInitialSelectionFocus
            && (revealRowIndex >= 0 || !_pendingRowRevealIndex.HasValue);
        // The pitch the reader's initial sync will run with on the server: that sync
        // reaches the server ahead of this call's result, so a pitch adopted from the
        // result has to re-run the window computation itself (below).
        var syncRowHeight = _rowHeightPx <= 0 ? 16 : _rowHeightPx;
        var attemptSignature = ComputeGridMetricsAttemptSignature();
        var resetGeneration = _gridMetricsResetGeneration;

        _gridDotNetRef ??= DotNetObjectReference.Create(this);
        _windowSelfRef ??= DotNetObjectReference.Create(this);

        GridHostInitResult? result;
        try
        {
            _gridMetricsRetryArmed = false;
            result = await module.InvokeAsync<GridHostInitResult?>(
                "initializeGridHost",
                _gridHostElement,
                _scrollElement,
                _gridFocusElement,
                _gridDotNetRef,
                _windowSelfRef,
                _deferredScrollLaneElement,
                _deferredScrollThumbElement,
                new
                {
                    keyboardTrap,
                    instantSelection,
                    cellMode = SelectionSettingsRef?.Mode == SelectionMode.Cell,
                    scrollSync,
                    headerDragPreview,
                    rowDragAutoScroll,
                    scrollbarActivity,
                    activeCellScrollSync,
                    clientNavigation,
                    measure,
                    measureGroupHeader,
                    useMeasuredRowHeight = RowHeight <= 0,
                    rowHeight = syncRowHeight,
                    windowScroll = registerWindow
                        ? new
                        {
                            scrollTrack = windowConfig.ScrollTrack,
                            boundaryGuard = windowConfig.BoundaryGuard,
                            boundaryTelemetry = windowConfig.BoundaryTelemetry,
                            overscanRows = windowConfig.OverscanRows,
                            guardRows = windowConfig.GuardRows,
                            wheelScale = windowConfig.WheelScale,
                            boundarySlowdown = windowConfig.BoundarySlowdown,
                            adaptivePacing = windowConfig.AdaptivePacing
                        }
                        : null,
                    revealRowIndex,
                    focus
                });
        }
        catch (Exception)
        {
            // Best-effort. The Ensure* hooks that follow in OnAfterRenderAsync issue
            // whatever is still unregistered on their own.
            return false;
        }

        if (result is not { Initialized: true })
            return false;

        if (keyboardTrap) _gridKeyboardTrapRegistered = true;
        if (instantSelection) _instantFeedbackRegistered = true;
        if (scrollSync) _gridScrollSyncRegistered = true;
        if (headerDragPreview) _headerDragPreviewRegistered = true;
        if (rowDragAutoScroll) _rowDragSelectionAutoScrollRegistered = true;
        if (scrollbarActivity) _scrollbarActivityRegistered = true;
        if (activeCellScrollSync) _activeCellScrollSyncRegistered = true;
        if (clientNavigation) _clientNavPreviewRegistered = true;

        if (result.Metrics is { } metrics)
            AdoptGridMetricsRead(metrics, attemptSignature, resetGeneration);
        ApplyMeasuredGroupHeaderHeight(result.GroupHeaderPx);

        // The reader's initial sync already ran on the server with syncRowHeight; when
        // the adopted pitch differs, the window and its spacer rows were sized from the
        // wrong pitch and nothing else would re-render them. Re-run the same window
        // computation with the adopted pitch — the one render the measured-first
        // ordering always paid.
        var adoptedRowHeight = _rowHeightPx <= 0 ? 16 : _rowHeightPx;
        if (result.WindowRegistered && Math.Abs(adoptedRowHeight - syncRowHeight) > 0.5)
        {
            if (_lastWindowClientHeight > 0)
                UpdateGridWindow(_lastWindowScrollTop, _lastWindowClientHeight);
            StateHasChanged();
        }

        // Recorded after the metrics were adopted so the snapshot holds the pitch the
        // reader was registered with; EnsureGridWindowScrollRegisteredAsync compares
        // against it on every render.
        if (result.WindowRegistered)
            RecordWindowScrollRegistration(windowConfig, Math.Round(adoptedRowHeight));

        // A reveal or selection requested while the call was in flight carries a
        // newer token and keeps its pending state.
        if (_pendingRowRevealToken == revealToken)
        {
            if (result.Revealed)
            {
                _pendingRowRevealIndex = null;
                _pendingRowRevealAttempts = 0;
            }
            if (result.Focused)
                _pendingInitialSelectionFocus = false;
        }

        return true;
    }

    /// <summary>Lets the next render fold new data-dependent work (a measurement, the
    /// window reader, a reveal, focus) into one <c>initializeGridHost</c> call. An
    /// initialization still in flight keeps its task so two never overlap; its
    /// leftovers reach the browser through the incremental hooks instead.</summary>
    private void ArmGridInteropInit()
    {
        if (_gridInteropInit is { IsCompleted: true })
            _gridInteropInit = null;
    }

    /// <summary>Set once <c>registerActiveCellScrollSync</c> has attached its
    /// MutationObserver to this grid's root element.</summary>
    private bool _activeCellScrollSyncRegistered;

    /// <summary>
    /// Attach the browser-side observer that scrolls the active row into view in
    /// the SAME painted frame as the highlight move (see
    /// <c>registerActiveCellScrollSync</c> in grid-control.js). Without it,
    /// keyboard navigation shows a one-frame flicker: the highlight lands first,
    /// the scroll correction arrives a round-trip later. The post-render pass in
    /// <see cref="EnsureActiveCellVisibleAsync"/> stays as the fallback — when the
    /// observer has already corrected, that pass early-outs inside its epsilon.
    /// </summary>
    private async Task EnsureActiveCellScrollSyncRegisteredAsync()
    {
        if (_activeCellScrollSyncRegistered)
            return;

        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync(
                "registerActiveCellScrollSync", _gridHostElement);
            _activeCellScrollSyncRegistered = true;
        }
        catch (Exception)
        {
            // Best-effort. Keyboard scroll still works via the post-render pass,
            // just one frame late.
        }
    }

    /// <summary>The reader configuration handed to <c>registerGridWindowScroll</c>: one
    /// source for the registration call, the recorded snapshot and the rebind check.</summary>
    private readonly record struct WindowScrollConfig(
        bool ScrollTrack,
        bool BoundaryGuard,
        bool BoundaryTelemetry,
        bool BoundarySlowdown,
        bool AdaptivePacing,
        int OverscanRows,
        int GuardRows,
        double WheelScale);

    private WindowScrollConfig GetWindowScrollConfig()
    {
        var boundaryGuard = EnableScrollBoundaryGuard && !ScrollTrack;
        var boundarySlowdown = EnableScrollBoundarySlowdown && boundaryGuard;
        return new WindowScrollConfig(
            ScrollTrack,
            boundaryGuard,
            EnableScrollBoundaryTelemetry && !ScrollTrack,
            boundarySlowdown,
            EnableAdaptiveWheelScrollPacing && boundarySlowdown,
            Math.Max(0, EffectiveWindowOverscanRows),
            Math.Max(0, WindowRefreshGuardRows),
            double.IsFinite(WheelScrollScale) ? Math.Clamp(WheelScrollScale, 0.1d, 2d) : 1d);
    }

    private void RecordWindowScrollRegistration(WindowScrollConfig config, double effectiveRowHeight)
    {
        _lastRegisteredScrollTrack = config.ScrollTrack;
        _lastRegisteredBoundaryGuard = config.BoundaryGuard;
        _lastRegisteredBoundarySlowdown = config.BoundarySlowdown;
        _lastRegisteredAdaptivePacing = config.AdaptivePacing;
        _lastRegisteredWheelScale = config.WheelScale;
        _lastRegisteredOverscanRows = config.OverscanRows;
        _lastRegisteredGuardRows = config.GuardRows;
        _lastRegisteredRowHeight = effectiveRowHeight;
        _windowScrollRegistered = true;
    }

    /// <summary>
    /// Attach (or detach) the rAF-throttled scroll reader that drives custom row
    /// windowing. Registered lazily the first time <see cref="UseRowWindowing"/> is
    /// active and the scroll container has been laid into the DOM; unregistered if
    /// the grid later leaves the windowed configuration (e.g. paging turned on or
    /// grouping applied). The JS export is idempotent, so a repeat call is safe.
    /// </summary>
    private bool _lastRegisteredScrollTrack = true;
    private bool _lastRegisteredBoundaryGuard;
    private bool _lastRegisteredBoundarySlowdown;
    private bool _lastRegisteredAdaptivePacing;
    private double _lastRegisteredWheelScale = 1d;
    // Geometry inputs the JS controller captures at registration time. These
    // became RUNTIME-dynamic with the cell budget (overscan/guard follow the
    // visible column count) and with row-height self-measurement — without them
    // in the comparison, Choose Columns halving a grid left JS running the old
    // guard math against a new window (the "stale scroll config" audit gap).
    private int _lastRegisteredOverscanRows = -1;
    private int _lastRegisteredGuardRows = -1;
    private double _lastRegisteredRowHeight = -1;

    private async Task EnsureGridWindowScrollRegisteredAsync()
    {
        try
        {
            if (UseRowWindowing || UseGroupedRowWindowing)
            {
                var config = GetWindowScrollConfig();
                var effectiveRowHeight = Math.Round(_rowHeightPx <= 0 ? 16 : _rowHeightPx);

                if (_windowScrollRegistered)
                {
                    bool configChanged = _lastRegisteredScrollTrack != config.ScrollTrack
                        || _lastRegisteredBoundaryGuard != config.BoundaryGuard
                        || _lastRegisteredBoundarySlowdown != config.BoundarySlowdown
                        || _lastRegisteredAdaptivePacing != config.AdaptivePacing
                        || Math.Abs(_lastRegisteredWheelScale - config.WheelScale) > 0.001
                        || _lastRegisteredOverscanRows != config.OverscanRows
                        || _lastRegisteredGuardRows != config.GuardRows
                        || Math.Abs(_lastRegisteredRowHeight - effectiveRowHeight) > 0.5;

                    if (!configChanged)
                        return;

                    // Never rebind mid-flight: registerGridWindowScroll disposes the
                    // deferred controller and the in-flight invocation queue, which
                    // would orphan an outstanding DOM-ack token. Ensure runs on every
                    // render, so a skipped rebind retries as soon as the pipeline is
                    // quiet.
                    if (_authoritativeWindowRenderPending
                        || _deferredScrollDiagnosticsPendingToken != 0
                        || _deferredScrollDiagnosticsActiveToken != 0)
                        return;
                }

                _gridJsModule ??= await ImportGridJsModuleAsync();
                _windowSelfRef ??= DotNetObjectReference.Create(this);
                await _gridJsModule.InvokeVoidAsync(
                    "registerGridWindowScroll",
                    _scrollElement,
                    _windowSelfRef,
                    config.ScrollTrack,
                    _deferredScrollLaneElement,
                    _deferredScrollThumbElement,
                    config.BoundaryGuard,
                    config.BoundaryTelemetry,
                    config.OverscanRows,
                    config.GuardRows,
                    _rowHeightPx <= 0 ? 16 : _rowHeightPx,
                    config.WheelScale,
                    config.BoundarySlowdown,
                    config.AdaptivePacing);

                RecordWindowScrollRegistration(config, effectiveRowHeight);
            }
            else if (_windowScrollRegistered && _gridJsModule != null)
            {
                await _gridJsModule.InvokeVoidAsync("unregisterGridWindowScroll", _scrollElement);
                _windowScrollRegistered = false;
            }
        }
        catch (Exception)
        {
            // Best-effort. Without the reader the window keeps its initial 60-row
            // slice (still correct, just non-scroll-tracking) instead of throwing.
        }
    }

    /// <summary>
    /// After the window offset was reset to the top on a list-identity change,
    /// pull the scroll container back to the top so the first paint of the reset
    /// window lands on real rows rather than the bottom spacer. Reuses the existing
    /// vertical scroll helper so sorting/filtering does not reset the column viewport.
    /// A paged grid has no window reader, but a page change (<see cref="GoToPage"/>,
    /// page size) and a return to page 1 (<see cref="ResetToFirstPage"/>) set the same
    /// flag: the page shows from its top, not at the previous scroll offset. A pending
    /// active-cell reveal clears the flag first.
    /// </summary>
    private async Task ApplyPendingWindowScrollResetAsync()
    {
        if (!_pendingWindowScrollReset)
            return;

        _pendingWindowScrollReset = false;

        var module = _windowScrollRegistered ? _gridJsModule
            : IsPagingActive ? _gridJsModule ??= await GetGridJsModuleAsync()
            : null;
        if (module == null)
            return;

        try
        {
            await module.InvokeVoidAsync("setGridScrollTop", _scrollElement, 0);
        }
        catch (Exception)
        {
            // Best-effort viewport correction.
        }
    }

    private async Task ApplyPendingRowRevealAsync()
    {
        if (!_pendingRowRevealIndex.HasValue)
            return;

        var displayRowIndex = _pendingRowRevealIndex.Value;
        _pendingRowRevealIndex = null;

        // Grouped windowing: the pending index is a flat display index, useless
        // against the grouped stream. Move the window to the ACTIVE row first
        // (records the entry's pixel top), and scroll by that instead of
        // index × rowHeight. The existing retry pass then fine-tunes against
        // the now-rendered DOM row.
        if (UseGroupedRowWindowing)
        {
            _groupedActiveEntryTopPx = -1;
            await EnsureWindowedActiveRowVisibleAsync();
        }

        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            var fallbackTop = UseGroupedRowWindowing && _groupedActiveEntryTopPx >= 0
                ? Math.Max(0, _groupedActiveEntryTopPx - 2 * _rowHeightPx)
                : Math.Max(0, displayRowIndex * _rowHeightPx);
            var revealed = await _gridJsModule.InvokeAsync<bool>(
                "scrollSelectedGridRowToTop",
                _gridHostElement,
                displayRowIndex,
                fallbackTop,
                true);

            if (!revealed && _pendingRowRevealAttempts < 2)
            {
                _pendingRowRevealAttempts++;
                _pendingRowRevealIndex = displayRowIndex;
                await InvokeAsync(StateHasChanged);
                return;
            }

            _pendingRowRevealAttempts = 0;
        }
        catch (Exception)
        {
            _pendingRowRevealAttempts = 0;
            // Selection remains valid if the browser is disconnecting or the
            // grid is removed before the best-effort viewport move completes.
        }
    }

    private async Task EnsureActiveCellVisibleAsync()
    {
        // With row windowing, a jump target (type-search hit, Home/End,
        // PageDown) is usually NOT in the rendered slice, so the DOM-element
        // based scroll below would find nothing to scroll to. Move the window to
        // the target row first, then let the element-based pass fine-tune.
        await EnsureWindowedActiveRowVisibleAsync();

        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("ensureActiveGridCellVisible", _gridHostElement);
        }
        catch (Exception)
        {
            // Best-effort viewport correction. Keyboard selection still moves
            // even if static assets are unavailable during circuit teardown.
        }
    }

    /// <summary>
    /// When row windowing is active, bring the active row into the rendered
    /// window if a jump landed outside it. The active cell's row index is a
    /// DataSource index, so we resolve the ITEM and find its position in the
    /// windowed display list (handles sort/filter reordering). We set
    /// <see cref="_winStart"/> directly (so it doesn't depend on the async
    /// rAF scroll reader) and sync the scrollbar to match.
    /// </summary>
    private async Task EnsureWindowedActiveRowVisibleAsync()
    {
        if (UseGroupedRowWindowing && _activeCell.HasValue)
        {
            var groupedItem = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
            if (groupedItem is null)
                return;
            var stream = BuildGroupedDisplayStream();
            var idx = stream.FindIndex(e => e.Kind == GroupedEntryKind.Item
                && EqualityComparer<TValue>.Default.Equals(e.Item, groupedItem));
            if (idx < 0)
                return;
            _groupedActiveEntryTopPx = _groupedPrefixPx![idx];
            if (idx >= _winStart && idx < _winStart + _winCount)
                return;
            var maxEntryStart = Math.Max(0, stream.Count - _winCount);
            _winStart = Math.Clamp(idx - EffectiveWindowOverscanRows, 0, maxEntryStart);
            await InvokeAsync(StateHasChanged);
            var groupedTarget = Math.Max(0, _groupedPrefixPx![idx] - 2 * _rowHeightPx);
            try
            {
                _gridJsModule ??= await ImportGridJsModuleAsync();
                await _gridJsModule.InvokeVoidAsync("setGridScrollTop", _scrollElement, groupedTarget);
            }
            catch (Exception)
            {
                // Best-effort; the window is already correct.
            }
            return;
        }

        if (!UseRowWindowing || !_activeCell.HasValue)
            return;

        var item = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
        if (item is null)
            return;

        var pagedList = PagedData as IList<TValue> ?? PagedData.ToList();
        var readOnlyPagedList = pagedList as IReadOnlyList<TValue> ?? pagedList.ToList();
        var displayIndex = TryGetBlazorServerDisplayIndex(
            readOnlyPagedList,
            item,
            _activeCell.Value.RowIndex,
            out var optimizedDisplayIndex)
            ? optimizedDisplayIndex
            : pagedList.IndexOf(item);
        if (displayIndex < 0)
            return;

        // Already inside the rendered slice — the element-based pass handles it.
        if (displayIndex >= _winStart && displayIndex < _winStart + _winCount)
            return;

        var maxStart = Math.Max(0, pagedList.Count - _winCount);
        _winStart = Math.Clamp(displayIndex - EffectiveWindowOverscanRows, 0, maxStart);
        await InvokeAsync(StateHasChanged);

        // Keep the scrollbar in sync with the new window (a couple of rows of
        // lead-in so the target isn't jammed against the top edge). Setting
        // scrollTop also re-fires the scroll reader, which re-confirms the window.
        var targetScrollTop = Math.Max(0, (displayIndex - 2) * _rowHeightPx);
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("setGridScrollTop", _scrollElement, targetScrollTop);
        }
        catch (Exception)
        {
            // Best-effort; the window is already correct even if the scrollbar
            // position lags.
        }
    }

    private async Task ResetInitialGridScrollIfNeededAsync(bool firstRender)
    {
        var hasData = HasAnyData;
        var hostRequested = _scrollToOriginPending;
        var shouldReset = hostRequested
            || (_initialScrollResetOnFirstRenderPending && firstRender)
            || (_initialScrollResetOnFirstDataPending && hasData);

        if (!shouldReset)
            return;

        // Single-flight: the pending reasons are claimed before the interop await, so the
        // after-render passes that overlap this call find nothing pending instead of each
        // sending the same reset again.
        var claimedFirstRender = _initialScrollResetOnFirstRenderPending && (hasData || firstRender);
        var claimedFirstData = _initialScrollResetOnFirstDataPending && hasData;
        if (hostRequested)
            _scrollToOriginPending = false;
        if (claimedFirstRender)
            _initialScrollResetOnFirstRenderPending = false;
        if (claimedFirstData)
            _initialScrollResetOnFirstDataPending = false;

        if (await ResetInitialGridScrollAsync())
            return;

        // Released on failure, so a circuit without JS interop retries on a later render.
        if (hostRequested)
            _scrollToOriginPending = true;
        if (claimedFirstRender)
            _initialScrollResetOnFirstRenderPending = true;
        if (claimedFirstData)
            _initialScrollResetOnFirstDataPending = true;
    }

    private async Task EnsurePendingFirstRowSelectionAsync()
    {
        if (!_pendingFirstRowSelection)
            return;

        if (!ShouldAutoSelectFirstRow())
        {
            _pendingFirstRowSelection = false;
            return;
        }

        var rows = GetVisibleRowItems();
        if (rows.Count == 0)
            return;

        _pendingFirstRowSelection = false;
        if (_selectedItems.Count > 0)
            return;

        await SelectFirstVisibleRowAsync(force: false);
        await InvokeAsync(StateHasChanged);
    }

    private void ApplyPendingInitialSelectionCell()
    {
        if (!_pendingInitialSelectionCell)
            return;

        _pendingInitialSelectionCell = false;
        if (!_lastSelectedRowIndex.HasValue)
            return;

        var columns = VisibleColumns.ToList();
        var selectedItem = GetItemAtResolvedRowIndex(_lastSelectedRowIndex.Value);
        var cellIndex = columns.FindIndex(c => IsKeyboardNavigationTargetColumn(c) && IsCellSelectable(selectedItem, c));
        if (cellIndex < 0)
            return;

        _activeCell = (_lastSelectedRowIndex.Value, cellIndex);
        _lastSelectedCell = _activeCell.Value;
    }

    private async Task CompleteInitialSelectionAsync()
    {
        if (!_pendingInitialSelectionReady || _pendingRowRevealIndex.HasValue)
            return;

        _pendingInitialSelectionReady = false;

        if (_pendingInitialSelectionFocus)
        {
            _pendingInitialSelectionFocus = false;
            await FocusGridHostAsync();
        }

        if (_pendingInitialSelectionNotification)
        {
            _pendingInitialSelectionNotification = false;
            await NotifySelectionChangedAsync(GridSelectionChangeSource.Programmatic);
        }

        if (InitialSelectionReady.HasDelegate)
            await InitialSelectionReady.InvokeAsync();
    }

    private bool ShouldAutoSelectFirstRow()
    {
        if (!AutoSelectFirstRow || !AllowSelection)
            return false;
        if (SelectionSettingsRef?.CheckboxOnly == true)
            return false;
        if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
            return false;
        if (ShouldHideGridContentForNoVisibleColumns)
            return false;

        return true;
    }

    private async Task SelectFirstVisibleRowAsync(bool force)
    {
        if (!ShouldAutoSelectFirstRow())
            return;

        var item = GetVisibleRowItems().FirstOrDefault();
        if (item == null)
            return;

        if (!force && _selectedItems.Count > 0)
            return;

        var rowIndex = ResolveRowIndex(item, 0);
        if (rowIndex < 0)
            rowIndex = 0;

        _focusedGroupPath = null;
        _selectedItems.Clear();
        _selectedItems.Add(item);
        _selectedCells.Clear();
        _lastSelectedItem = item;
        _lastSelectedRowIndex = rowIndex;

        _activeCell = VisibleColumns.Any() ? (rowIndex, 0) : null;
        if (_activeCell.HasValue)
            _lastSelectedCell = _activeCell.Value;

        if (EventsRef?.RowSelected.HasDelegate == true)
        {
            await EventsRef.RowSelected.InvokeAsync(new RowSelectEventArgs<TValue>
            {
                Data = item,
                RowIndex = rowIndex
            });
        }

        await NotifySelectionChangedAsync(GridSelectionChangeSource.Programmatic);
        if (_filterPopupField == null)
            await FocusGridHostAsync();
    }

    private void QueueFilterPopupFocus(FilterPopupFocusTarget target)
    {
        if (_filterPopupField != null)
            _pendingFilterPopupFocusTarget = target;
    }

    private async Task RestoreFilterPopupFocusAsync()
    {
        if (_filterPopupField == null || !_pendingFilterPopupFocusTarget.HasValue)
            return;

        _pendingFilterPopupFocusTarget = null;
        var element = _filterConditionInputRef;

        try
        {
            var module = await GetGridJsModuleAsync();
            if (module != null)
            {
                await module.InvokeVoidAsync("focusInputAtEnd", element);
                return;
            }
        }
        catch (Exception)
        {
            // Fall back to Blazor's native focus helper below.
        }

        try
        {
            await element.FocusAsync(preventScroll: true);
        }
        catch
        {
            // The popup may have closed or the field may have rerendered away.
        }
    }

    private async Task<bool> ResetInitialGridScrollAsync()
    {
        try
        {
            var module = await GetGridJsModuleAsync();
            if (module == null)
                return false;

            await module.InvokeVoidAsync("resetInitialGridScroll", _gridHostElement);
            return true;
        }
        catch (Exception)
        {
            // Best-effort initial viewport correction. If JS interop is not
            // available yet, the first-data pass will retry on a later render.
            return false;
        }
    }

    private int GetKeyboardPageRowCount()
    {
        // Measured scrollport minus the measured sticky header is the true number of
        // rows a PageUp/PageDown should travel. The estimate below it had to guess
        // BOTH terms — an 18px row and a 24px header allowance — and neither matches
        // any real theme, so a page used to land the active row at an arbitrary
        // offset from the header.
        if (_measuredViewportPx > 0 && _rowHeightPx > 0)
        {
            var visiblePx = Math.Max(0, _measuredViewportPx - _measuredHeaderPx);
            return Math.Max(1, (int)Math.Floor(visiblePx / _rowHeightPx));
        }

        if (TryParsePixelSize(Height ?? string.Empty, out var heightPx))
        {
            var rowHeight = RowHeight > 0 ? RowHeight : Math.Max(18, (int)Math.Ceiling(MinRowHeight));
            return Math.Max(1, (int)Math.Floor(Math.Max(0, heightPx - 24) / rowHeight));
        }

        return IsPagingActive && _pageState.PageSize > 0
            ? Math.Max(1, Math.Min(_pageState.PageSize, 20))
            : 20;
    }

    /// <summary>
    /// Static-asset path to <c>grid-control.js</c>. Resolved from the
    /// executing assembly's simple name so the same source line works for
    /// both packages: each consumer reaches the static web asset under
    /// that package's assembly name. Keep the path computed
    /// (not a string literal) so the FlexCore ↔ FlexKit byte-identical-
    /// source rule holds.
    /// </summary>
    /// <remarks>Versioned per build: the module URL is not fingerprinted by
    /// the asset pipeline, so without the cache-buster a browser can keep
    /// executing a STALE grid-control.js forever (Safari held one across many
    /// fixes while the fingerprinted CSS updated — fresh look, old behavior).</remarks>
    private static string GridJsModulePath =>
        FxJsAsset.Versioned($"./_content/{typeof(GridControl<TValue>).Assembly.GetName().Name}/grid-control.js");

    /// <summary>
    /// Single-flight import of grid-control.js. Every caller that needs the module
    /// awaits the same pending import, so render passes that overlap on Blazor Server
    /// request it once per grid instance. A failed import clears the pending task and
    /// rethrows, so each caller keeps its own best-effort handling and a later one
    /// retries.
    /// </summary>
    private async Task<IJSObjectReference> ImportGridJsModuleAsync()
    {
        if (_gridJsModule != null)
            return _gridJsModule;

        var import = _gridJsModuleImport ??= JsRuntime
            .InvokeAsync<IJSObjectReference>("import", GridJsModulePath)
            .AsTask();
        try
        {
            return _gridJsModule ??= await import;
        }
        catch
        {
            if (ReferenceEquals(_gridJsModuleImport, import))
                _gridJsModuleImport = null;
            throw;
        }
    }

    private async ValueTask<IJSObjectReference?> GetGridJsModuleAsync()
    {
        try
        {
            return await ImportGridJsModuleAsync();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Pulls the saved <see cref="GridSettings"/> for the current
    /// <see cref="PersistenceKey"/> and applies them: column order, visibility
    /// overrides, header overrides, runtime widths, group descriptors. Sets
    /// <see cref="_gridSettingsLoaded"/> at the end so subsequent user
    /// mutations trigger a save (this initial apply must NOT save itself).</summary>
    private async Task LoadGridSettingsAsync()
    {
        if (string.IsNullOrEmpty(PersistenceKey) || GridSettingsStore == null) return;
        try
        {
            var settings = await GridSettingsStore.LoadAsync(PersistenceKey);
            if (settings == null)
            {
                _gridSettingsLoaded = true;
                _lastAppliedColumnSignature = ComputeColumnSignature();
                return;
            }
            ApplyLoadedSettings(settings);
            _gridSettingsLoaded = true;
            _lastAppliedSettings = settings;
            _lastAppliedColumnSignature = ComputeColumnSignature();
            StateHasChanged();
        }
        catch (Exception)
        {
            // Don't take down the grid if persistence fails — just behave as
            // if no saved settings existed. Mark loaded so saves still fire
            // for ongoing user mutations.
            _gridSettingsLoaded = true;
        }
    }

    /// <summary>Walks <see cref="GridSettings"/> and applies each piece to
    /// the current column instances. Shared between the initial load and the
    /// post-rebuild re-apply path.</summary>
    private void ApplyLoadedSettings(GridSettings settings)
    {
        if (settings.HeaderOverrides != null)
        {
            foreach (var kv in settings.HeaderOverrides)
                _headerOverrides[kv.Key] = kv.Value;
        }
        if (settings.Visibility != null)
        {
            foreach (var kv in settings.Visibility)
                _visibilityOverrides[kv.Key] = kv.Value;
        }
        if (settings.Widths != null)
        {
            foreach (var col in EffectiveColumns)
                if (settings.Widths.TryGetValue(col.Field, out var w))
                {
                    col.RuntimeWidth = w;
                    RememberUserColumnWidth(col);
                }
        }
        if (settings.FrozenPositions != null)
        {
            foreach (var col in EffectiveColumns)
                if (settings.FrozenPositions.TryGetValue(col.Field, out var position))
                    col.SetRuntimeFrozenPosition(position);
        }
        if (settings.ColumnOrder is { Count: > 0 })
            ApplyEffectiveColumnOrder(settings.ColumnOrder);
        if (settings.GroupColumns != null)
        {
            _groupDescriptors.Clear();
            foreach (var f in settings.GroupColumns)
            {
                var col = EffectiveColumns.FirstOrDefault(c =>
                    string.Equals(c.Field, f, StringComparison.OrdinalIgnoreCase));
                if (col == null) continue;
                _groupDescriptors.Add(new GroupDescriptor
                {
                    Field = f,
                    HeaderText = col.DisplayHeader
                });
            }
        }
        if (settings.PageWidth.HasValue)
        {
            _runtimePageWidth = settings.PageWidth.Value;
            _runtimeWidthMode = settings.PageWidth.Value ? GridWidthMode.FillAvailable : GridWidthMode.FitColumns;
            if (settings.PageWidth.Value)
                _pageWidthFitPending = true;
        }
    }

    private string ComputeColumnSignature() => string.Join("|", EffectiveColumns.Select(c => c.Field));

    /// <summary>Re-applies the cached saved settings whenever the host
    /// rebuilds the columns (a fresh <c>&lt;GridColumnsBase&gt;</c> keyed on a
    /// version counter — e.g. FAssembly's <c>ItemsGridLayoutVersion</c> after
    /// a Pricing Community change reloads the layout dict from the database).
    /// New <see cref="GridColumn"/> instances arrive in the host's default
    /// order with no <c>RuntimeWidth</c>; without this pass the user's
    /// last-saved order/widths would be silently lost mid-session.</summary>
    private void ReapplyAfterRebuildIfNeeded()
    {
        if (!_gridSettingsLoaded || _lastAppliedSettings == null || !EffectiveColumns.Any())
            return;
        var sig = ComputeColumnSignature();
        if (sig == _lastAppliedColumnSignature) return;
        ApplyLoadedSettings(_lastAppliedSettings);
        // After ReorderColumns the signature has changed again — capture
        // the post-apply value so we don't loop on the next render.
        _lastAppliedColumnSignature = ComputeColumnSignature();
        StateHasChanged();
    }

    /// <summary>Variant of <see cref="SaveGridSettingsAsync"/> that takes the
    /// post-mutation column list as an explicit snapshot rather than reading
    /// the live <see cref="Columns"/> collection. Used after
    /// <see cref="OnColumnsChosen"/> fires, where the host's update is async
    /// (a version bump that triggers Blazor to rebuild the columns) and the
    /// live collection still reflects the pre-OK state.</summary>
    private async Task SaveSnapshotSettingsAsync(List<ChooseColumnDescriptor> snapshot)
    {
        if (!_gridSettingsLoaded || string.IsNullOrEmpty(PersistenceKey) || GridSettingsStore == null)
            return;

        var settings = BuildChooseColumnsSnapshotSettings(snapshot);
        _lastAppliedSettings = settings;
        // Don't capture column signature here — the host's column rebuild is
        // async, so the live signature will diverge in a moment and trigger
        // ReapplyAfterRebuildIfNeeded as intended.
        try { await GridSettingsStore.SaveAsync(PersistenceKey, settings); }
        catch (Exception) { /* persistence shouldn't surface errors */ }
    }

    private GridSettings BuildChooseColumnsSnapshotSettings(IReadOnlyList<ChooseColumnDescriptor> snapshot)
    {
        var order = new List<string>();
        var visibility = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var column in snapshot)
        {
            if (string.IsNullOrWhiteSpace(column.Field))
                continue;

            order.Add(column.Field);
            visibility[column.Field] = column.Visible;
        }

        return new GridSettings
        {
            ColumnOrder     = order,
            Visibility      = visibility,
            // Carry forward any existing user state for fields the dialog
            // didn't touch — widths, header overrides, group columns. A
            // BestFitOnLoad grid's opening-fit widths are not the user's.
            Widths          = EffectiveColumns.Where(c => c.RuntimeWidth.HasValue && !string.IsNullOrEmpty(c.Field)
                                                          && (!BestFitOnLoad || IsUserSizedColumn(c) || IsPageWidthSized(c)))
                                     .ToDictionary(c => c.Field, c => c.RuntimeWidth!.Value),
            FrozenPositions = EffectiveColumns.Where(c => !string.IsNullOrEmpty(c.Field))
                                     .ToDictionary(c => c.Field, c => c.EffectiveIsFrozen
                                         ? (FrozenColumnPosition?)c.EffectiveFrozenPosition
                                         : null),
            HeaderOverrides = _headerOverrides.Count > 0 ? new Dictionary<string, string>(_headerOverrides) : null,
            GroupColumns    = _groupDescriptors.Select(g => g.Field).ToList(),
            PageWidth       = _runtimePageWidth
        };
    }

    /// <summary>Writes the grid's current user-modifiable state to the
    /// configured store. No-op when persistence is off or the initial load
    /// hasn't happened yet (we don't want to save the unloaded blank state
    /// over a previously-saved one).</summary>
    /// <summary>Builds a snapshot of every persistable aspect of the grid's
    /// current state. Shared by the IGridSettingsStore save path and the
    /// <see cref="OnLayoutChanged"/> event so both stay in sync.</summary>
    /// <param name="userWidthsOnly">For the saved settings, <see cref="OnLayoutChanged"/> and GetState: a
    /// BestFitOnLoad grid leaves out the widths its opening fit gave, which are not the user's.</param>
    private GridSettings BuildCurrentSnapshot(bool userWidthsOnly = false)
    {
        var keepFitWidths = !userWidthsOnly || !BestFitOnLoad;
        return new GridSettings
        {
            ColumnOrder     = EffectiveColumns.Select(c => c.Field).Where(f => !string.IsNullOrEmpty(f)).ToList(),
            Visibility      = _visibilityOverrides.Count > 0 ? new Dictionary<string, bool>(_visibilityOverrides) : null,
            HeaderOverrides = _headerOverrides.Count > 0 ? new Dictionary<string, string>(_headerOverrides) : null,
            Widths          = EffectiveColumns.Where(c => c.RuntimeWidth.HasValue && !string.IsNullOrEmpty(c.Field)
                                                          && (keepFitWidths || IsUserSizedColumn(c) || IsPageWidthSized(c)))
                                     .ToDictionary(c => c.Field, c => c.RuntimeWidth!.Value),
            FrozenPositions = EffectiveColumns.Where(c => !string.IsNullOrEmpty(c.Field))
                                     .ToDictionary(c => c.Field, c => c.EffectiveIsFrozen
                                         ? (FrozenColumnPosition?)c.EffectiveFrozenPosition
                                         : null),
            GroupColumns    = _groupDescriptors.Select(g => g.Field).ToList(),
            PageWidth       = _runtimePageWidth
        };
    }

    /// <summary>Fires <see cref="OnLayoutChanged"/> with the current snapshot
    /// when a host has subscribed. Called from every user-mutation handler
    /// other than <see cref="ChooseColumnsOk"/> (which uses
    /// <see cref="OnColumnsChosen"/> with the dialog snapshot instead, since
    /// the host's rebuild is async at that point).</summary>
    private async Task FireLayoutChangedAsync(
        GridSettings? snapshot = null,
        GridStateChangeKind changeKind = GridStateChangeKind.Columns)
    {
        if (OnLayoutChanged.HasDelegate)
            await OnLayoutChanged.InvokeAsync(snapshot ?? BuildCurrentSnapshot(userWidthsOnly: true));
        await NotifyGridStateChangedAsync(changeKind);
    }

    private async Task SaveGridSettingsAsync()
    {
        if (!_gridSettingsLoaded || string.IsNullOrEmpty(PersistenceKey) || GridSettingsStore == null)
            return;

        var settings = BuildCurrentSnapshot(userWidthsOnly: true);
        // Refresh the cache so the post-rebuild re-apply uses the latest
        // user state (otherwise a host-triggered rebuild after a user mutation
        // would re-apply pre-mutation state from the previous load).
        _lastAppliedSettings = settings;
        _lastAppliedColumnSignature = ComputeColumnSignature();
        try
        {
            await GridSettingsStore.SaveAsync(PersistenceKey, settings);
        }
        catch (Exception)
        {
            // Persistence failures shouldn't reach the user — the worst case
            // is the user's customization doesn't survive next session.
        }
    }

    protected override void OnParametersSet()
    {
        ValidateItemsProviderConfiguration();

        // Cell templates and popup hosts commonly mutate a row directly, then
        // re-render with the same DataSource instance. That host render is the
        // only generic notification GridControl receives, so discard cached
        // display text while retaining the expensive row/navigation indexes.
        InvalidateBlazorServerHostDisplayValues();

        var resolvedPageSize = ResolvedPageSize;
        if (_lastHostResolvedPageSize != resolvedPageSize)
        {
            _pageState.PageSize = resolvedPageSize;
            _lastHostResolvedPageSize = resolvedPageSize;
            ResetToFirstPage();
        }

        var dataCount = GetCurrentDataSourceCount();
        if (dataCount >= 0)
        {
            _pageState.TotalRecords = dataCount;
            EnsureCurrentPageInRange();
        }
        if (PageWidth != _lastPageWidthParam)
        {
            _lastPageWidthParam = PageWidth;
            _runtimePageWidth = null;
            _runtimeWidthMode = null;
            if (PageWidth)
                _pageWidthFitPending = true;
        }
        if (WidthMode != _lastWidthModeParam)
        {
            _lastWidthModeParam = WidthMode;
            _runtimeWidthMode = null;
        }
        _autoWidthPending = true;
        EnsureThemeInitialized();
        EnsureAdvancedViewInitialized();
        SyncPrintDefaults();
        ResetFiltersIfDataSourceChanged();
        ClearSelectionIfDataSourceChanged();

        // Apply DefaultGroupsCollapsed once on first parameter set so all groups
        // start collapsed. Subsequent parameter changes won't re-collapse — the
        // user's manual expand/collapse state takes over.
        if (DefaultGroupsCollapsed && !_appliedDefaultCollapsed)
        {
            _allGroupsCollapsed = true;
            _expandAllGroups = false;
            _appliedDefaultCollapsed = true;
        }

        SyncGroupDescriptorsFromParameter();
        SyncBlazorServerOptimizationState(_lastSelectionDataSourceSignature);
        ApplyInitialSelectionIfNeeded();

        // A consumer that turns pivoting off (e.g. AllowPivoting bound to a
        // toggle) while the grid is still in pivot mode would otherwise strand
        // it: the pivot body stops rendering but _pivotMode stays true, leaving a
        // blank grid. Exit pivot cleanly so it falls back to the normal row body.
        if (!AllowPivoting && _pivotMode)
        {
            _pivotMode = false;
            _activeOptionsPanel = GridOptionsPanel.None;
        }
    }

    private void ApplyInitialSelectionIfNeeded()
    {
        if (!InitialSelectedRowIndex.HasValue)
        {
            _initialSelectionRequestCaptured = false;
            _lastInitialSelectedRowIndex = null;
            return;
        }

        var requestedIndex = InitialSelectedRowIndex.Value;
        var signature = ComputeSelectionDataSourceSignature();
        if (_initialSelectionRequestCaptured
            && signature.Equals(_lastInitialSelectionDataSourceSignature)
            && _lastInitialSelectedRowIndex == requestedIndex)
        {
            return;
        }

        _initialSelectionRequestCaptured = true;
        _lastInitialSelectionDataSourceSignature = signature;
        _lastInitialSelectedRowIndex = requestedIndex;
        _pendingInitialSelectionReady = true;
        _pendingInitialSelectionFocus = false;
        _pendingInitialSelectionNotification = false;
        _pendingInitialSelectionCell = false;
        _pendingRowRevealIndex = null;
        _pendingRowRevealAttempts = 0;

        if (!AllowSelection)
            return;

        var displayedRows = PagedData;
        var rows = displayedRows as IList<TValue> ?? displayedRows.ToList();
        if (requestedIndex < 0 || requestedIndex >= rows.Count)
            return;

        var item = rows[requestedIndex];
        _focusedGroupPath = null;
        _selectedItems.Clear();
        _selectedItems.Add(item);
        _selectedCells.Clear();
        _lastSelectedItem = item;
        var resolvedRowIndex = ResolveRowIndex(item, requestedIndex);
        _lastSelectedRowIndex = resolvedRowIndex < 0 ? requestedIndex : resolvedRowIndex;

        _initialScrollResetOnFirstRenderPending = false;
        _initialScrollResetOnFirstDataPending = false;
        _pendingWindowScrollReset = false;

        if (UseRowWindowing)
        {
            var maxStart = Math.Max(0, rows.Count - _winCount);
            _winStart = Math.Clamp(requestedIndex - EffectiveWindowOverscanRows, 0, maxStart);
            _lastWindowListSignature = ComputeWindowListSignature(rows);
            ClearPreserveRowWindowOnNextListChange();
        }

        _pendingInitialSelectionCell = true;
        _pendingInitialSelectionFocus = FocusInitialSelection;
        _pendingInitialSelectionNotification = NotifyInitialSelectionChanged;
        _pendingRowRevealIndex = requestedIndex;
        _pendingRowRevealToken++;
        ArmGridInteropInit();
    }

    private void SyncPrintDefaults()
    {
        var defaultsChanged = !_printDefaultsInitialized
            || _lastDefaultPrintOrientation != DefaultPrintOrientation
            || _lastDefaultPrintPageSize != DefaultPrintPageSize
            || _lastDefaultPrintColumnLayout != DefaultPrintColumnLayout
            || _lastDefaultPrintGridLines != DefaultPrintGridLines
            || _lastDefaultPrintZoomMode != DefaultPrintZoomMode
            || _lastDefaultPrintZoomPercent != ClampPrintZoomPercent(DefaultPrintZoomPercent);

        if (!defaultsChanged)
            return;

        _lastDefaultPrintOrientation = DefaultPrintOrientation;
        _lastDefaultPrintPageSize = DefaultPrintPageSize;
        _lastDefaultPrintColumnLayout = DefaultPrintColumnLayout;
        _lastDefaultPrintGridLines = DefaultPrintGridLines;
        _lastDefaultPrintZoomMode = DefaultPrintZoomMode;
        _lastDefaultPrintZoomPercent = ClampPrintZoomPercent(DefaultPrintZoomPercent);
        _printDefaultsInitialized = true;

        if (_showPrintOptionsDialog)
            return;

        _printOrientation = DefaultPrintOrientation;
        _printPageSize = DefaultPrintPageSize;
        _printColumnLayout = DefaultPrintColumnLayout;
        _printShowGridLines = DefaultPrintGridLines;
        _printZoomMode = DefaultPrintZoomMode;
        _printZoomPercent = ClampPrintZoomPercent(DefaultPrintZoomPercent);
    }

    private void ResetFiltersIfDataSourceChanged()
    {
        var signature = ComputeSelectionDataSourceSignature();
        if (!_filterDataSourceCaptured)
        {
            _lastFilterDataSource = DataSource;
            _lastFilterDataSourceSignature = signature;
            _filterDataSourceCaptured = true;
            return;
        }

        if (signature.Equals(_lastFilterDataSourceSignature))
        {
            _lastFilterDataSource = DataSource;
            return;
        }

        _lastFilterDataSource = DataSource;
        _lastFilterDataSourceSignature = signature;
        if (ClearFiltersOnDataSourceChange)
        {
            // New data sends a paged grid back to page 1; one that leaves a later
            // page shows page 1 from its top, one already on page 1 keeps its place.
            var leftLaterPage = _pageState.CurrentPage > 1;
            ClearAllFilterState();
            if (leftLaterPage && IsPagingActive)
                _pendingWindowScrollReset = true;
        }
    }

    private void ClearSelectionIfDataSourceChanged()
    {
        var signature = ComputeSelectionDataSourceSignature();
        if (!_selectionDataSourceCaptured)
        {
            _lastSelectionDataSource = DataSource;
            _lastSelectionDataSourceSignature = signature;
            _selectionDataSourceCaptured = true;
            _pendingFirstRowSelection = AutoSelectFirstRow;
            return;
        }

        if (signature.Equals(_lastSelectionDataSourceSignature))
        {
            _lastSelectionDataSource = DataSource;
            return;
        }

        _lastSelectionDataSource = DataSource;
        _lastSelectionDataSourceSignature = signature;
        _runtimeRowHeights.Clear();
        // A new data source can bring a different row height (RowHeightSelector, a
        // theme swap on the host form) — re-measure instead of trusting the old pitch.
        _gridMetricsMeasured = false;
        _gridMetricsAttemptSignature = null;
        _gridMetricsResetGeneration++;
        ArmGridInteropInit();
        ClearTransientSelectionState(clearRows: true);
        _pendingFirstRowSelection = AutoSelectFirstRow;
    }

    private DataSourceSelectionSignature ComputeSelectionDataSourceSignature()
    {
        if (DataSource == null)
            return new DataSourceSelectionSignature(0, 0);

        var hash = new HashCode();
        var count = 0;

        if (DataSource is IList<TValue> list)
        {
            count = list.Count;
            AddSelectionSignatureSamples(ref hash, list);
            return new DataSourceSelectionSignature(count, hash.ToHashCode());
        }

        if (DataSource is IReadOnlyList<TValue> readOnlyList)
        {
            count = readOnlyList.Count;
            AddSelectionSignatureSamples(ref hash, readOnlyList);
            return new DataSourceSelectionSignature(count, hash.ToHashCode());
        }

        foreach (var item in DataSource)
        {
            if (count < 32 || count % 128 == 0)
                hash.Add(GetSelectionIdentityHash(item));
            count++;
        }

        return new DataSourceSelectionSignature(count, hash.ToHashCode());
    }

    private static void AddSelectionSignatureSamples(ref HashCode hash, IReadOnlyList<TValue> list)
    {
        var limit = Math.Min(list.Count, 32);
        for (var i = 0; i < limit; i++)
            hash.Add(GetSelectionIdentityHash(list[i]));

        if (list.Count > limit)
            hash.Add(GetSelectionIdentityHash(list[^1]));
    }

    private static void AddSelectionSignatureSamples(ref HashCode hash, IList<TValue> list)
    {
        var limit = Math.Min(list.Count, 32);
        for (var i = 0; i < limit; i++)
            hash.Add(GetSelectionIdentityHash(list[i]));

        if (list.Count > limit)
            hash.Add(GetSelectionIdentityHash(list[list.Count - 1]));
    }

    private static int GetSelectionIdentityHash(TValue? item)
    {
        if (item == null)
            return 0;

        var type = item.GetType();
        return type.IsValueType || item is string
            ? EqualityComparer<TValue>.Default.GetHashCode(item)
            : RuntimeHelpers.GetHashCode(item);
    }

    private void ClearTransientSelectionState(bool clearRows)
    {
        if (clearRows)
            _selectedItems.Clear();

        _selectedCells.Clear();
        _activeCell = null;
        _pointerFillCell = null;
        _lastSelectedCell = null;
        _lastSelectedRowIndex = null;
        _dragAnchorRowIndex = null;
        _dragAnchorItem = default;
        _lastSelectedItem = default;
        _isDragSelecting = false;
        _suppressNextClickAfterDragSelect = false;
        ClearCellDragState();

        _typeAheadBuffer = "";
        ResetRowSelectionTypeAheadTarget();
        _batchEditItem = default;
        _batchEditRowIndex = -1;
        _batchEditField = null;
        _batchEditValue = null;
        _batchEditDirty = false;
        _batchEditReplaceOnFirstInput = false;
        _batchDropdownOpenOnRender = false;
        _batchDropdownEditorRef = null;
        ClearMouseDownClosedDropdownOpenSuppression();
        ClearBatchDropdownTypeSelectBuffer();
        _pendingBatchEditFocus = false;
        _pendingBatchEditSelectAll = false;
        _pendingBatchEditClientX = null;
        _batchEditHostKeyHandoffOpen = false;
        _pendingBatchEditScrollIntoView = false;
        ClearKeyboardNavigationSource();
    }

    // ── Sorting ──────────────────────────────────────────────────────────

    private Task HandleHeaderClickAsync(MouseEventArgs e, GridColumn col)
    {
        _headerPointerFocusPending = false;
        if (_suppressHeaderClickAfterGripPress)
        {
            _suppressHeaderClickAfterGripPress = false;
            // A click without a click count comes from the keyboard or assistive technology,
            // never from the grip press.
            if (e.Detail > 0)
                return Task.CompletedTask;
        }
        if (HeaderClickShowsColumns && (EnableHeaderContextMenu || ShowColumnMenu))
        {
            OpenHeaderContextMenu(e, col.Field);
            return Task.CompletedTask;
        }
        return HandleSort(col);
    }

    private async Task HandleSort(GridColumn col)
    {
        // A header click "selects" that column for type-search, whether or not
        // the click also sorts (owner directive 2026-08-01).
        if (!string.IsNullOrEmpty(col.Field))
        {
            _typeSearchHeaderField = col.Field;
            // Also with a cursor: the sort or the host's reload can still drop it.
            _headerSeedField = col.Field;
        }

        if (!AllowSorting || !col.AllowSorting || string.IsNullOrEmpty(col.Field))
            return;

        var state = GetColumnState(col.Field);

        // Fire Sorting event
        if (EventsRef?.Sorting.HasDelegate == true)
        {
            var args = new SortEventArgs
            {
                Field = col.Field,
                Direction = state.SortDirection == SortDirection.Ascending
                    ? SortDirection.Descending : SortDirection.Ascending
            };
            await EventsRef.Sorting.InvokeAsync(args);
            if (args.Cancel) return;
        }

        // Header clicks replace the sort; multiple levels are set in the Sort dialog.
        foreach (var kvp in _columnStates)
            if (!string.Equals(kvp.Key, col.Field, StringComparison.OrdinalIgnoreCase))
                kvp.Value.SortDirection = null;
        _sortPriorityFields.RemoveAll(field =>
            !string.Equals(field, col.Field, StringComparison.OrdinalIgnoreCase));

        // Toggle
        if (!state.SortDirection.HasValue)
        {
            state.SortDirection = SortDirection.Ascending;
            EnsureSortPriority(col.Field);
        }
        else if (state.SortDirection == SortDirection.Ascending)
            state.SortDirection = SortDirection.Descending;
        else
        {
            state.SortDirection = null;
            RemoveSortPriority(col.Field);
        }

        ResetToFirstPage();
        LogGridAction("Sorted", $"{col.Field} {(state.SortDirection?.ToString() ?? "Cleared")}", col.Field);
        RecordGridSortGraph(GetActiveSortDescriptors(), "HeaderClick", col.Field, state.SortDirection?.ToString() ?? "Cleared");

        if (EventsRef?.Sorted.HasDelegate == true)
            await EventsRef.Sorted.InvokeAsync(new SortEventArgs { Field = col.Field, Direction = state.SortDirection ?? SortDirection.Ascending });

        if (UsesItemsProvider)
            await ReloadItemsAsync();

        _pendingFirstRowSelection = false;
        await SelectFirstVisibleRowAsync(force: true);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Sorting);
    }

    // ── Filtering ────────────────────────────────────────────────────────

    private async Task<bool> ApplyFilter(
        string field,
        string? value,
        TextFilterOperator? filterOperator = null,
        bool finalizeUpdate = true)
    {
        var state = GetColumnState(field);

        if (EventsRef?.Filtering.HasDelegate == true)
        {
            var clearEpoch = FilterClearEpoch(field);
            var args = new FilterEventArgs { Field = field, Value = value };
            await EventsRef.Filtering.InvokeAsync(args);
            if (args.Cancel) return false;
            // Cleared (or reset / restored) while the host decided: the clear wins.
            if (clearEpoch != FilterClearEpoch(field)) return false;
        }

        state.FilterValue = string.IsNullOrWhiteSpace(value) ? null : value;
        state.FilterOperator = filterOperator ?? state.FilterOperator;
        state.CheckedNumericRangeKeys.Clear();
        state.UseNumericRangeFilter = false;
        state.NumericFilterMin = null;
        state.NumericFilterMax = null;
        state.UseNumericBoundsFilter = false;
        ResetToFirstPage();

        if (finalizeUpdate)
            LogGridAction("Filtered", string.IsNullOrWhiteSpace(value) ? $"{field}=(cleared)" : $"{field}={value}", field);

        if (finalizeUpdate && EventsRef?.Filtered.HasDelegate == true)
            await EventsRef.Filtered.InvokeAsync(new FilterEventArgs { Field = field, Value = value });

        if (finalizeUpdate)
        {
            if (UsesItemsProvider)
                await ReloadItemsAsync();

            await NotifyGridStateChangedAsync(GridStateChangeKind.Filtering);
        }

        return true;
    }

    private (int All, int Field) FilterClearEpoch(string field) =>
        (_filterClearEpoch, _filterClearEpochs.GetValueOrDefault(field));

    private async Task ToggleFilterPopup(string field, MouseEventArgs e)
    {
        if (_filterPopupField == field)
        {
            CloseFilterPopup();
            return;
        }

        _filterPopupField = field;
        SeedFilterPopupDraft(field);
        _filterPopupX = e.ClientX;
        _filterPopupY = e.ClientY;
        await InvokeAsync(StateHasChanged);
        await LoadProviderFilterValuesAsync(field);
    }

    private void CloseFilterPopup()
    {
        CancelProviderFilterValuesLoad();
        _filterPopupField = null;
        _filterChecklistSearchDraft = string.Empty;
        _filterChecklistDraftTouched = false;
        _filterChecklistCommitError = null;
        _filterPopupDragRegistered = false;
        CancelFilterPopupTyping(discard: true);
    }

    private Task ToggleCheckboxFilter(string field, string value)
    {
        var selected = !IsFilterValueChecked(field, value);
        return SetFilterValueChecked(field, value, selected);
    }

    private void ClearFilter(string field)
    {
        if (_filterRowDebounce.Remove(field, out var pending))
        {
            pending.Cancel();
            pending.Dispose();
        }

        _filterClearEpochs[field] = _filterClearEpochs.GetValueOrDefault(field) + 1;
        var state = GetColumnState(field);
        ResetColumnFilterState(state);
        _simpleColumnFilters.Remove(field);
        _filterRowDrafts.Remove(field);
        _filterRowOperators.Remove(field);
        ReseedFilterRowBox(field);
        _columnAdvancedFilters.Remove(field);
        _columnCheckboxFilters.Remove(field);
        ResetFilterPopupDraft(field);
        ResetToFirstPage();
        ClearPassViewMemos();
        InvalidateBlazorServerOptimizationCaches();
    }

    private async Task ClearFilterFromPopup(string field)
    {
        ClearFilter(field);
        ResetFilterPopupDraft(field);
        if (UsesItemsProvider)
            await ReloadItemsAsync();
        await InvokeAsync(StateHasChanged);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Filtering);
    }

    /// <summary>The in-header clear affordance: the "filter applied"
    /// dot is a click-to-clear ×. Clears the column's ACTUAL filter (not just
    /// the popup draft) and closes the popup when it is showing this field.
    /// Component-receiver click, so the implicit render recomputes the view —
    /// the same pipeline as the popup's Clear Filter button.</summary>
    private async Task ClearFilterFromHeader(string field)
    {
        ClearFilter(field);
        if (string.Equals(_filterPopupField, field, StringComparison.Ordinal))
            CloseFilterPopup();
        if (UsesItemsProvider)
            await ReloadItemsAsync();
        await InvokeAsync(StateHasChanged);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Filtering);
    }

    private void ResetFilterPopupDraft(string field)
    {
        _numericFilterMinText.Remove(field);
        _numericFilterMaxText.Remove(field);
        if (string.Equals(_filterPopupField, field, StringComparison.Ordinal))
        {
            var state = GetColumnState(field);
            var column = FindColumnByField(field);
            var defaultOperator = column == null
                ? TextFilterOperator.Contains
                : GetDefaultFilterOperator(column);
            _filterTextDraft = "";
            _secondFilterTextDraft = "";
            _filterOperatorDraft = defaultOperator;
            _secondFilterOperatorDraft = defaultOperator;
            _filterLogicalOperatorDraft = state.LogicalFilterOperator;
            _blankRowFilterDraft = BlankRowFilterMode.All;
            _filterCheckedDraft = new HashSet<string>(GetDistinctValues(field), FilterTextComparer);
            _filterChecklistSearchDraft = string.Empty;
            _filterChecklistDraftTouched = false;
            _filterChecklistCommitError = null;
            _filterPopupDraftGeneration++;
            _filterPopupAutoFocusTarget = null;
            _filterPopupApplyRejected = false;
            _filterPopupCommitApplyRejected = false;
            CancelFilterPopupTyping(discard: true);
        }
    }

    private static void ResetColumnFilterState(ColumnState state)
    {
        state.FilterValue = null;
        state.SecondFilterValue = null;
        state.FilterOperator = TextFilterOperator.Contains;
        state.SecondFilterOperator = TextFilterOperator.Contains;
        state.LogicalFilterOperator = LogicalFilterOperator.And;
        state.BlankRowFilter = BlankRowFilterMode.All;
        state.CheckedFilterValues.Clear();
        state.UseCheckedFilter = false;
        state.CheckedNumericRangeKeys.Clear();
        state.UseNumericRangeFilter = false;
        state.NumericFilterMin = null;
        state.NumericFilterMax = null;
        state.UseNumericBoundsFilter = false;
    }

    private void ClearAllFilterState()
    {
        _filterClearEpoch++;
        foreach (var state in _columnStates.Values)
            ResetColumnFilterState(state);

        _numericFilterMinText.Clear();
        _numericFilterMaxText.Clear();
        ClearExpressionFilterState();
        _filterPopupField = null;
        _filterTextDraft = "";
        _secondFilterTextDraft = "";
        _filterOperatorDraft = TextFilterOperator.Contains;
        _secondFilterOperatorDraft = TextFilterOperator.Contains;
        _filterLogicalOperatorDraft = LogicalFilterOperator.And;
        _blankRowFilterDraft = BlankRowFilterMode.All;
        _filterOperatorDraftsByField.Clear();
        _filterCheckedDraft.Clear();
        _filterChecklistSearchDraft = string.Empty;
        _filterChecklistDraftTouched = false;
        _filterChecklistCommitError = null;
        _simpleColumnFilters.Clear();
        foreach (var pending in _filterRowDebounce.Values)
        {
            pending.Cancel();
            pending.Dispose();
        }
        _filterRowDebounce.Clear();
        _filterRowDrafts.Clear();
        _filterRowOperators.Clear();
        _filterRowBoxGeneration++;
        _columnAdvancedFilters.Clear();
        _columnCheckboxFilters.Clear();
        _restoredProviderNumericRanges.Clear();
        _pageState.CurrentPage = 1;
    }

    private List<string> GetDistinctValues(string field)
    {
        return GetDistinctFilterValueCandidates(field)
            .Select(candidate => candidate.Value)
            .ToList();
    }

    // ── Search ───────────────────────────────────────────────────────────

    // The search box keeps its text in the browser while typing and hands the
    // grid one committed value (Enter, Tab or leaving the box): one filter
    // recompute and one grid render per commit, no server traffic per key.
    private int _searchBoxGeneration;   // @key of the search box; bump = re-seed from SearchText

    private EventCallback<string?>? _searchBoxCommitted;
    private EventCallback<string?> SearchBoxCommitted => SearchAsYouType ? default
        : _searchBoxCommitted ??= NonRenderingEventHandler.Create<string?>(ApplySearchTextAsync);

    // Search as you type: each input reports the text without a render; the search
    // applies once typing pauses (ImmediateModeDelay), or at once on Enter, Tab or
    // leaving the box.
    private string? _pendingSearchText;
    private CancellationTokenSource? _searchCts;
    private (int Generation, Action<string?> Typed)? _searchBoxTyped;
    private Action<string?>? SearchBoxTyped
    {
        get
        {
            if (!SearchAsYouType)
                return null;
            var generation = _searchBoxGeneration;
            if (_searchBoxTyped is { } cached && cached.Generation == generation)
                return cached.Typed;
            // A box replaced by a re-seed (state restore) can still report a late
            // input; its generation no longer matches, so it is ignored.
            Action<string?> typed = text =>
            {
                if (generation != _searchBoxGeneration)
                    return;
                _pendingSearchText = text ?? string.Empty;
                _ = ApplySearchAfterDelayAsync();
            };
            _searchBoxTyped = (generation, typed);
            return typed;
        }
    }
    private EventCallback<KeyboardEventArgs>? _searchBoxKeyDown;
    private EventCallback<KeyboardEventArgs> SearchBoxKeyDown => !SearchAsYouType ? CommitKeyDown
        : _searchBoxKeyDown ??= NonRenderingEventHandler.Create<KeyboardEventArgs>(
            e => IsApplyNowKey(e) ? ApplyPendingSearchTextAsync() : Task.CompletedTask);
    private EventCallback? _searchBoxLeft;
    private EventCallback SearchBoxLeft => !SearchAsYouType ? default
        : _searchBoxLeft ??= new EventCallback(null, (Func<Task>)ApplyPendingSearchTextAsync);

    private async Task ApplySearchAfterDelayAsync()
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        try
        {
            if (EffectiveFilterDelay > 0)
                await Task.Delay(EffectiveFilterDelay, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;     // a newer key, or Enter / Tab / leaving the box, owns the search
        }
        if (ReferenceEquals(cts, _searchCts))
            await InvokeAsync(ApplyPendingSearchTextAsync);
    }

    private Task ApplyPendingSearchTextAsync()
    {
        _searchCts?.Cancel();
        _searchCts = null;
        var text = _pendingSearchText;
        _pendingSearchText = null;
        return text == null ? Task.CompletedTask : ApplySearchTextAsync(text);
    }

    // The keys that apply typed text at once while searching as you type.
    private static bool IsApplyNowKey(KeyboardEventArgs e) =>
        !e.AltKey && !e.CtrlKey && !e.MetaKey && !e.IsComposing && e.Key is "Enter" or "NumpadEnter" or "Tab";

    // The grid's own text boxes commit through ValueChanged; their OnKeyDown only
    // switches the commit keys (Enter, Tab, arrows) on.
    private static readonly EventCallback<KeyboardEventArgs> CommitKeyDown =
        NonRenderingEventHandler.Create<KeyboardEventArgs>(_ => { });

    private async Task ApplySearchTextAsync(string? text)
    {
        text ??= string.Empty;
        if (string.Equals(text, SearchText ?? string.Empty, StringComparison.Ordinal))
            return;

        SearchText = text;
        LogGridAction("Searched", string.IsNullOrWhiteSpace(text) ? "(cleared)" : text);
        ResetToFirstPage();
        if (UsesItemsProvider)
            await ReloadItemsAsync();
        else
            await InvokeAsync(StateHasChanged);

        if (!string.IsNullOrWhiteSpace(text))
        {
            var matchCount = UsesItemsProvider ? SafeTotalRowCount() : GetFilteredRecords().Count();
            RecordGridFindGraph("SearchBar", text, "AllColumns", "Filter", matchCount, matchCount > 0 ? 1 : 0, SafeTotalRowCount());
        }

        await NotifyGridStateChangedAsync(GridStateChangeKind.Search);
    }

    /// <summary>True when any column filter or the expression filter is applied —
    /// gates the group-bar Clear-all-filters button.</summary>
    private bool HasAnyActiveFilter =>
        _expressionFilterRoot != null
        || _columnStates.Values.Any(state => state.FilterActive)
        || _simpleColumnFilters.Count > 0
        || _columnAdvancedFilters.Values.Any(IsAdvancedFilterCriteriaActive)
        || _columnCheckboxFilters.Count > 0;

    // ── Paging ───────────────────────────────────────────────────────────

    /// <summary>Back to page 1 after a sort, filter, search, grouping or page-size
    /// change. A paged grid also shows page 1 from its top, not at the old scroll
    /// offset; an active-cell or row reveal still takes the scroll.</summary>
    private void ResetToFirstPage()
    {
        _pageState.CurrentPage = 1;
        if (IsPagingActive)
            _pendingWindowScrollReset = true;
    }

    private void EnsureCurrentPageInRange()
    {
        if (_pageState.CurrentPage < 1)
        {
            _pageState.CurrentPage = 1;
            return;
        }

        var totalPages = _pageState.TotalPages;
        if (_pageState.CurrentPage > totalPages)
            _pageState.CurrentPage = totalPages;
    }

    private async Task GoToPage(int page)
    {
        if (!UsesItemsProvider && _pageState.TotalRecords == 0)
        {
            _pageState.TotalRecords = GetPassSortedRows().Count;
        }
        EnsureCurrentPageInRange();
        if (page < 1 || page > _pageState.TotalPages || page == _pageState.CurrentPage)
            return;

        if (EventsRef?.PageChanging.HasDelegate == true)
        {
            var args = new PageChangeEventArgs { PreviousPage = _pageState.CurrentPage, CurrentPage = page };
            await EventsRef.PageChanging.InvokeAsync(args);
            if (args.Cancel) return;
        }

        var prev = _pageState.CurrentPage;
        _pageState.CurrentPage = page;
        LogGridAction("PageChanged", $"Page {page}", $"From {prev}");

        if (EventsRef?.PageChanged.HasDelegate == true)
            await EventsRef.PageChanged.InvokeAsync(new PageChangeEventArgs { PreviousPage = prev, CurrentPage = page });

        ClearPassViewMemos();
        if (UsesItemsProvider)
            await ReloadItemsAsync();

        _pendingWindowScrollReset = true;
        await NotifyGridStateChangedAsync(GridStateChangeKind.Paging);
        await InvokeAsync(StateHasChanged);
    }

    private void HandlePageSizeChange(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), out var size))
        {
            _ = HandlePageSizeValueChanged(size);
        }
    }

    private IEnumerable<PageSizeChoice> PageSizeChoices =>
        ResolvedPageSizes.Select(size => new PageSizeChoice(size, size <= 0 ? "All" : $"{size} / page"));

    private async Task HandlePageSizeValueChanged(int size)
    {
        _pageState.PageSize = size;
        _pageState.CurrentPage = 1;
        LogGridAction("PageSizeChanged", size <= 0 ? "All" : $"{size}/page");
        ClearPassViewMemos();
        if (UsesItemsProvider)
            await ReloadItemsAsync();

        _pendingWindowScrollReset = true;
        await NotifyGridStateChangedAsync(GridStateChangeKind.Paging);
        await InvokeAsync(StateHasChanged);
    }

    private sealed record PageSizeChoice(int Value, string Text);

    private IEnumerable<int> GetPageNumbers()
    {
        var total = _pageState.TotalPages;
        var current = _pageState.CurrentPage;
        var count = ResolvedPageButtonCount;

        var start = Math.Max(1, current - count / 2);
        var end = Math.Min(total, start + count - 1);
        start = Math.Max(1, end - count + 1);

        return Enumerable.Range(start, end - start + 1);
    }

    // ── Selection ────────────────────────────────────────────────────────

    private async Task HandleRowClick(TValue item, int rowIndex, MouseEventArgs? mouseArgs = null)
        => await TrackPointerSelectionAsync(() => HandleRowClickCore(item, rowIndex, mouseArgs));

    private async Task HandleRowClickCore(TValue item, int rowIndex, MouseEventArgs? mouseArgs)
    {
        if (_cellClickHandledForPress)
        {
            _cellClickHandledForPress = false;
            return;
        }

        if (await CommitPendingTypeAheadFromPointerAsync())
            return;

        // Commit any in-progress batch cell edit when clicking away
        if (!await CommitBatchEdit())
            return;
        ClearTypeSearchBuffer();
        _typeSearchHeaderField = null; // a row click retargets type-search to the clicked cell
        _headerSeedField = null;
        ClearKeyboardNavigationSource();
        if (mouseArgs?.ShiftKey != true)
            ClearKeyboardRangeSelectionAnchor();

        // If the mouseup that just preceded this click came at the end of
        // a drag-select, the selection was already established by
        // HandleRowMouseEnter. Swallow the click so the normal SelectRow
        // path doesn't collapse the range back to a single row.
        if (ConsumeDragSelectClickSuppression())
            return;
        _dragAnchorRowIndex = null;
        _dragAnchorItem = default;

        if (EventsRef?.OnRecordClick.HasDelegate == true)
            await EventsRef.OnRecordClick.InvokeAsync(new CellClickEventArgs<TValue> { Data = item, RowIndex = rowIndex });

        if (!AllowSelection) return;
        if (SelectionSettingsRef?.Mode == SelectionMode.Cell && SelectionSettingsRef?.CheckboxOnly != true)
            return;

        await SelectRow(item, rowIndex, mouseArgs);
        await FocusGridHostAsync();
    }

    // ── Drag-select ──────────────────────────────────────────────────────
    //
    // Spreadsheet-style click-and-drag selection across rows. Mousedown on
    // a row in SelectionType.Multiple sets the anchor; subsequent
    // mouseenters with the left button still held extend the range from
    // anchor to current row, replacing any previous selection. The
    // trailing click event (browsers fire click after every mouseup) is
    // swallowed by HandleRowClick when _isDragSelecting is true so the
    // drag's selection survives.

    // Rec 1 — mousedown/mouseup/focusout are ARMING events: they carry no
    // visual of their own (the instant row preview is client-side JS, editors
    // render explicitly inside TryStartBatchEdit, commit paths render where
    // they act), so their EventCallbacks run on a non-rendering receiver and
    // skip the implicit re-render. A physical click then costs ONE
    // authoritative render — the click's.
    // Built through NonRenderingEventHandler (an IHandleEvent that forwards
    // without StateHasChanged) and cached once per grid: a method group handed
    // straight to EventCallback.Factory has this grid as Delegate.Target, which
    // Blazor prefers over the supplied marker receiver — so the previous form
    // re-rendered the whole grid on every mouseup and every (bubbling) focusout.
    private EventCallback<FocusEventArgs>? _nonRenderingGridFocusOut;
    private EventCallback<FocusEventArgs> NonRenderingGridFocusOut =>
        _nonRenderingGridFocusOut ??= NonRenderingEventHandler.Create<FocusEventArgs>(HandleGridFocusOut);

    private EventCallback<MouseEventArgs>? _nonRenderingGridMouseUp;
    private EventCallback<MouseEventArgs> NonRenderingGridMouseUp =>
        _nonRenderingGridMouseUp ??= NonRenderingEventHandler.Create<MouseEventArgs>(HandleGridMouseUp);

    private EventCallback<MouseEventArgs> NonRenderingRowMouseDown(TValue item, int rowIndex) =>
        EventCallback.Factory.Create<MouseEventArgs>(NonRenderingEventReceiver.Instance,
            (Action<MouseEventArgs>)(e => HandleRowMouseDown(item, rowIndex, e)));

    private void HandleRowMouseDown(TValue item, int rowIndex, MouseEventArgs args)
    {
        _cellClickHandledForPress = false;

        if (!AllowRowDragSelection) return;

        // Only the primary button (Button == 0) starts a drag. Right-click
        // and middle-click should not select.
        if (args.Button != 0) return;

        // Modifier keys are reserved for SelectRow's range/toggle gestures —
        // letting them seed a drag here would clobber Ctrl+click toggling
        // and confuse Shift+click range extension. Plain clicks only.
        if (args.CtrlKey || args.MetaKey || args.ShiftKey) return;

        if (SelectionSettingsRef?.Mode == SelectionMode.Cell && SelectionSettingsRef?.CheckboxOnly != true)
            return;

        var selType = SelectionSettingsRef?.Type ?? SelectionType.Single;
        if (selType != SelectionType.Multiple) return;
        if (!AllowSelection) return;

        _dragAnchorItem = item;
        _dragAnchorRowIndex = ResolveRowIndex(item, rowIndex);
        _isDragSelecting = false;   // promoted to the first drag-extend callback
        _suppressNextClickAfterDragSelect = false;

        // Drag tracking runs in the browser (grid-control.js): pointer position is
        // sampled per animation frame and the server is called only when the hovered
        // ROW changes, with a client-painted preview for instant feedback. The old
        // per-<tr>/<td> mouseenter server events made a 20-row drag cost 70+ serial
        // round-trips and stalled visibly off-LAN.
        var anchorVisibleIndex = GetVisibleRowItems().IndexOf(item);
        if (anchorVisibleIndex >= 0)
            _ = RegisterDragSelectionCaptureAsync("row", anchorVisibleIndex, null);

        // Wipe any document-level text selection left over from earlier
        // interactions (or from a browser that paints a transient
        // selection on the mousedown itself, before user-select: none
        // takes effect). Fire-and-forget — we don't await it because
        // mousedown handlers must stay synchronous to keep click ordering
        // predictable, and the helper is idempotent / cheap.
        _ = ClearGridTextSelectionAsync();
    }

    private async Task HandleCellMouseDown(TValue item, int rowIndex, int cellIndex, MouseEventArgs args)
    {
        _cellClickHandledForPress = false;
        _pressWasOnAlreadyActiveCell = false;
        var resolvedRowIndex = ResolveRowIndex(item, rowIndex);
        var mouseDownColumn = VisibleColumns.ElementAtOrDefault(cellIndex);

        if (!IsCellSelectable(item, mouseDownColumn))
        {
            await SynchronizeClientBufferedBatchEditorValueAsync();
            await CommitBatchEdit();
            return;
        }

        if (args.Button == 0)
        {
            var previousActiveCell = _activeCell;
            var activeCellChanged = previousActiveCell?.RowIndex != resolvedRowIndex
                || previousActiveCell?.CellIndex != cellIndex;
            _pressWasOnAlreadyActiveCell = !activeCellChanged;

            if (BatchEditBehavior == GridBatchEditBehavior.SingleCell
                && activeCellChanged
                && _typeAheadBuffer.Length > 0)
            {
                var preserveSelection = HasSingleCellBulkEditSelection()
                    && _selectedCells.Contains((resolvedRowIndex, cellIndex));
                if (await CommitPendingSingleCellTypeAheadAsync() && preserveSelection)
                {
                    _suppressNextPointerSelectionAfterTypeAheadCommit = true;
                    return;
                }
            }

            // MultiRow twin of the block above. VB6's grid ends an in-cell
            // edit and fires AfterEdit (the mass-edit fan-out) whenever the editor is
            // LEFT by ANY means, clicking included; here only Enter/Tab committed the
            // row-selection type-over because the pointer commit lived in the CLICK
            // handlers, which run after this mousedown has already retargeted the
            // type-ahead and wiped the buffer. Commit on the mousedown itself, before
            // SetActiveCell/CaptureRowSelectionTypeAheadTarget, keeping the selection
            // (same as the pointer path in CommitPendingTypeAheadFromPointerAsync).
            if (BatchEditBehavior != GridBatchEditBehavior.SingleCell
                && _batchEditItem == null
                && _typeAheadBuffer.Length > 0
                && HasRowSelectionTypeAheadSelection())
            {
                await CommitPendingRowSelectionTypeAheadAsync(collapseSelection: false);
            }

            if (activeCellChanged && IsBatchEditingDifferentCell(item, mouseDownColumn))
            {
                // A different-cell mousedown precedes the ClientBuffered blur.
                // Capture the browser-owned text before this path commits and
                // removes the current editor.
                await SynchronizeClientBufferedBatchEditorValueAsync();
                if (!await CommitBatchEdit())
                    return;
                StateHasChanged();   // commit teardown must not wait for the click render
            }

            _pendingActiveCellScrollIntoView = false;
            SetActiveCell(resolvedRowIndex, cellIndex);
            if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
                _selectedItems.Clear();

            ClearKeyboardNavigationSource();
            if (!args.ShiftKey)
                ClearKeyboardRangeSelectionAnchor();
            CaptureRowSelectionTypeAheadTarget(cellIndex);
            if (CanStartSingleCellColumnDrag(cellIndex))
            {
                _cellDragAnchor = (resolvedRowIndex, cellIndex);
                _isCellDragSelecting = false;
                var anchorVisibleIndex = GetVisibleRowItems().IndexOf(item);
                var anchorField = VisibleColumns.ElementAtOrDefault(cellIndex)?.Field;
                if (anchorVisibleIndex >= 0 && !string.IsNullOrEmpty(anchorField))
                    _ = RegisterDragSelectionCaptureAsync("cell", anchorVisibleIndex, anchorField);
            }

            var isPlainMouseDown = !args.CtrlKey && !args.MetaKey && !args.ShiftKey;
            if (isPlainMouseDown && CanStartSingleCellClosedDropdownEdit(mouseDownColumn, item))
            {
                var wasBatchEditingCell = !string.IsNullOrWhiteSpace(mouseDownColumn?.Field)
                    && IsBatchEditing(item, mouseDownColumn.Field);
                var started = await TryStartBatchEdit(item, resolvedRowIndex, mouseDownColumn!, args.ClientX, openDropdownOnRender: false, selectAllOnStart: true);
                if (started && !wasBatchEditingCell)
                {
                    ArmMouseDownClosedDropdownOpenSuppression(item, mouseDownColumn!.Field);
                    await FocusGridHostAsync();
                }
            }
            else if (isPlainMouseDown && CanStartMouseDownBatchDropdownEdit(mouseDownColumn, item))
            {
                // Owner standard (2026-07-30): a dropdown cell NEVER opens its list
                // on the first click. First click = closed editor (arrow + frame),
                // second click opens — same feel as the SingleCell branch above.
                // This branch used to pass openDropdownOnRender:true (instant open),
                // which also made the cell unselectable: with no isPlainMouseDown
                // gate, even Ctrl/Shift-clicks started an edit instead of extending
                // the multi-select.
                var wasBatchEditingCell = !string.IsNullOrWhiteSpace(mouseDownColumn?.Field)
                    && IsBatchEditing(item, mouseDownColumn.Field);
                // The click belonging to this SAME press must be swallowed whole: it
                // must not upgrade the closed editor to open (two-click feel), and it
                // must not run SelectRow — a plain-click collapse here would wipe a
                // multi-row selection right before a fan-out edit (select N rows,
                // edit one ItemType, CommitBatchEdit fans out).
                //
                // Arm BEFORE the await, not after: TryStartBatchEdit yields (the
                // host's OnCellEdit callback, commit, StateHasChanged), and Blazor
                // Server delivers this press's queued CLICK during those yields.
                // Arming afterwards loses that race and the click leg instant-opens
                // the list — seen on FAssembly ItemType/PriceLevel, whose OnCellEdit
                // handler widens the window, while PO Setup's bare grid won it.
                if (!wasBatchEditingCell)
                    ArmRetargetedBatchEditClickSuppression(item, mouseDownColumn!.Field);
                var started = await TryStartBatchEdit(item, resolvedRowIndex, mouseDownColumn!, args.ClientX, openDropdownOnRender: false, selectAllOnStart: true);
                if (started && !wasBatchEditingCell)
                {
                    await FocusGridHostAsync();
                }
                else if (!started && !wasBatchEditingCell)
                {
                    // Edit never started (veto, checkbox, …) — let the click behave
                    // normally instead of leaving a stale one-shot suppression.
                    ClearRetargetedBatchEditClickSuppression();
                }
            }
            else if (isPlainMouseDown && CanStartMouseDownDateCalendarEdit(mouseDownColumn, item))
            {
                // A date cell whose calendar is a visible option shows its editor
                // (input + calendar button) on the FIRST click, like the closed
                // dropdown above — the affordance must be visible on selection,
                // not only after a double-click.
                var wasBatchEditingCell = !string.IsNullOrWhiteSpace(mouseDownColumn?.Field)
                    && IsBatchEditing(item, mouseDownColumn.Field);
                if (!wasBatchEditingCell)
                    ArmRetargetedBatchEditClickSuppression(item, mouseDownColumn!.Field);
                var started = await TryStartBatchEdit(item, resolvedRowIndex, mouseDownColumn!, args.ClientX, openDropdownOnRender: false, selectAllOnStart: true);
                if (started && !wasBatchEditingCell)
                {
                    // Focus the HOST until the editor's input takes over: keys
                    // typed during the mount round-trip land on the host, where
                    // the pending-editor bridge routes them into the editor's
                    // DOM value. Without this they die on <body> and the first
                    // typed character is eaten.
                    await FocusGridHostAsync();
                }
                else if (!started && !wasBatchEditingCell)
                {
                    ClearRetargetedBatchEditClickSuppression();
                }
            }
        }

        // Data cells stop mousedown propagation so popup/template buttons do
        // not also trigger the row handler. Start the same row drag protocol
        // here, now with the cell known, so the anchor cell can reveal its
        // flat "..." button while the user is selecting a range.
        HandleRowMouseDown(item, rowIndex, args);
    }

    private bool CanStartSingleCellClosedDropdownEdit(GridColumn? col, TValue item)
    {
        return SingleCellColumnMassEditEnabled
            && col != null
            && EditSettingsRef?.AllowEditing == true
            && EditSettingsRef.Mode == EditMode.Batch
            && col.AllowEditing
            && !col.IsPrimaryKey
            && !string.IsNullOrEmpty(col.Field)
            && col.Type != ColumnType.CheckBox
            && HasEditOptions(col, item);
    }

    private bool CanStartMouseDownBatchDropdownEdit(GridColumn? col, TValue item)
    {
        if (SingleCellColumnMassEditEnabled)
            return false;

        return col != null
            && EditSettingsRef?.AllowEditing == true
            && EditSettingsRef.Mode == EditMode.Batch
            && col.AllowEditing
            && !col.IsPrimaryKey
            && !string.IsNullOrEmpty(col.Field)
            && col.Type != ColumnType.CheckBox
            && HasEditOptions(col, item)
            && col.OpenEditOptionsOnEdit;
    }

    private bool CanStartMouseDownDateCalendarEdit(GridColumn? col, TValue item)
    {
        return col != null
            && EditSettingsRef?.AllowEditing == true
            && EditSettingsRef.Mode == EditMode.Batch
            && col.AllowEditing
            && !col.IsPrimaryKey
            && !string.IsNullOrEmpty(col.Field)
            && col.Type == ColumnType.Date
            && col.OpenDateCalendarOnDoubleClick
            && !HasEditOptions(col, item);
    }

    private void ArmRetargetedBatchEditClickSuppression(TValue item, string? field)
    {
        _mouseStartedBatchEditItem = item;
        _mouseStartedBatchEditField = field;
        _mouseStartedBatchEditUtc = DateTime.UtcNow;
        _suppressRetargetedBatchEditClick = true;
    }

    private bool ShouldSuppressRetargetedBatchEditClick(TValue item, GridColumn? col)
    {
        if (!_suppressRetargetedBatchEditClick)
            return false;

        // 10s, not 1s: this one-shot is consumed by the very next click on the grid,
        // so the TTL only matters when that click never arrives (drag released off
        // the cell). A COLD first edit (host OnCellEdit gates, JIT, SQL warmup) can
        // take >1s between the arming mousedown and its own click being processed —
        // with a 1s TTL that click slipped through and instant-opened the dropdown
        // (traced live on FAssembly ItemType). A stale 10s suppression merely
        // swallows one later click on the same cell, which under the two-click
        // standard is indistinguishable from normal behavior.
        if ((DateTime.UtcNow - _mouseStartedBatchEditUtc).TotalMilliseconds > 10000)
        {
            ClearRetargetedBatchEditClickSuppression();
            return false;
        }

        var isOriginalCell = col != null
            && !string.IsNullOrWhiteSpace(col.Field)
            && EqualityComparer<TValue>.Default.Equals(item, _mouseStartedBatchEditItem!)
            && string.Equals(col.Field, _mouseStartedBatchEditField, StringComparison.OrdinalIgnoreCase);

        ClearRetargetedBatchEditClickSuppression();
        return !isOriginalCell;
    }

    private void ClearRetargetedBatchEditClickSuppression()
    {
        _suppressRetargetedBatchEditClick = false;
        _mouseStartedBatchEditItem = default;
        _mouseStartedBatchEditField = null;
        _mouseStartedBatchEditUtc = DateTime.MinValue;
    }

    private void ArmMouseDownClosedDropdownOpenSuppression(TValue item, string? field)
    {
        _mouseDownClosedDropdownItem = item;
        _mouseDownClosedDropdownField = field;
        _mouseDownClosedDropdownUtc = DateTime.UtcNow;
        _suppressMouseDownClosedDropdownOpenClick = true;
    }

    private bool ShouldSuppressMouseDownClosedDropdownOpen(TValue item, GridColumn? col)
    {
        if (!_suppressMouseDownClosedDropdownOpenClick)
            return false;

        if ((DateTime.UtcNow - _mouseDownClosedDropdownUtc).TotalMilliseconds > 1000)
        {
            ClearMouseDownClosedDropdownOpenSuppression();
            return false;
        }

        var isOriginalCell = col != null
            && !string.IsNullOrWhiteSpace(col.Field)
            && EqualityComparer<TValue>.Default.Equals(item, _mouseDownClosedDropdownItem!)
            && string.Equals(col.Field, _mouseDownClosedDropdownField, StringComparison.OrdinalIgnoreCase);

        ClearMouseDownClosedDropdownOpenSuppression();
        return isOriginalCell;
    }

    private void ClearMouseDownClosedDropdownOpenSuppression()
    {
        _suppressMouseDownClosedDropdownOpenClick = false;
        _mouseDownClosedDropdownItem = default;
        _mouseDownClosedDropdownField = null;
        _mouseDownClosedDropdownUtc = DateTime.MinValue;
    }

    private void ClearBatchDropdownTypeSelectBuffer()
    {
        _batchDropdownTypeSelectBuffer = "";
        _batchDropdownTypeSelectLastInputUtc = DateTime.MinValue;
    }

    private void HandleCellContextMenu(TValue item, int rowIndex, int cellIndex, MouseEventArgs args)
    {
        var resolvedRowIndex = ResolveRowIndex(item, rowIndex);
        // The right-clicked record is current, so no group header is. A grid that opted in also
        // drops the header highlight; any other grid paints exactly as before.
        _focusedGroup = null;
        if (FocusGroupHeaderOnContextMenu)
            _focusedGroupPath = null;
        if (ColumnMenuOnCells && !EnableCellContextMenu
            && VisibleColumns.ElementAtOrDefault(cellIndex) is { Field.Length: > 0 } menuColumn)
            OpenHeaderContextMenu(args, menuColumn.Field);
        if (!IsCellSelectable(item, VisibleColumns.ElementAtOrDefault(cellIndex)))
        {
            // No cell cursor on a blocked cell, but the current RECORD still follows the
            // right-click: unless the host sets EnableCellContextMenu the event bubbles on
            // to OnContextMenu, and its menu would otherwise act on the previous row.
            _lastSelectedItem = item;
            _lastSelectedRowIndex = resolvedRowIndex;
            return;
        }
        SetActiveCell(resolvedRowIndex, cellIndex);
        _lastSelectedCell = (resolvedRowIndex, cellIndex);
        _lastSelectedItem = item;
        _lastSelectedRowIndex = resolvedRowIndex;
        ClearKeyboardNavigationSource();
        CaptureRowSelectionTypeAheadTarget(cellIndex);

        if (!EnableCellContextMenu)
            return;

        var visibleColumns = VisibleColumns.ToList();
        if (cellIndex < 0 || cellIndex >= visibleColumns.Count)
            return;

        _cellContextMenuItem = item;
        _cellContextMenuColumn = visibleColumns[cellIndex];
        _cellContextMenuX = Math.Max(0, args.ClientX);
        _cellContextMenuY = Math.Max(0, args.ClientY);
        _showCellContextMenu = true;
        OpenMenuKeyboardNav();
        _showHeaderContextMenu = false;
        _showInsertColumnSubmenu = false;
    }

    private void CloseCellContextMenu()
    {
        _showCellContextMenu = false;
        _cellContextMenuItem = default;
        _cellContextMenuColumn = null;
    }

    private bool CanReadCellContext => _cellContextMenuItem is not null && _cellContextMenuColumn is not null;

    private bool CanApplyCellContextEdit => CanEditCellContextColumn(_cellContextMenuColumn);

    private bool CanEditCellContextColumn(GridColumn? col)
    {
        return EnableCellContextMenu
            && col is not null
            && col.AllowEditing
            && !col.IsPrimaryKey
            && !string.IsNullOrWhiteSpace(col.Field)
            && EditSettingsRef?.AllowEditing == true;
    }

    private async Task CellContextCutAsync()
    {
        if (!CanApplyCellContextEdit)
            return;

        var text = GetCellContextText();
        await WriteCellContextClipboardAsync(text);
        await CommitCellContextValueAsync(GetCellContextDeleteValue(_cellContextMenuColumn!));
        CloseCellContextMenu();
    }

    private async Task CellContextCopyAsync()
    {
        if (!CanReadCellContext)
            return;

        await WriteCellContextClipboardAsync(GetCellContextText());
        CloseCellContextMenu();
    }

    private async Task CellContextPasteAsync()
    {
        if (!CanApplyCellContextEdit || _cellContextMenuColumn is null)
            return;

        var text = await ReadCellContextClipboardAsync();
        if (text is null)
        {
            CloseCellContextMenu();
            return;
        }

        await CommitCellContextValueAsync(CoerceCellContextText(_cellContextMenuColumn, text));
        CloseCellContextMenu();
    }

    private async Task CellContextDeleteAsync()
    {
        if (!CanApplyCellContextEdit || _cellContextMenuColumn is null)
            return;

        await CommitCellContextValueAsync(GetCellContextDeleteValue(_cellContextMenuColumn));
        CloseCellContextMenu();
    }

    private string GetCellContextText()
    {
        return _cellContextMenuItem is null || _cellContextMenuColumn is null
            ? string.Empty
            : GetCellDisplayValue(_cellContextMenuItem, _cellContextMenuColumn);
    }

    private async Task WriteCellContextClipboardAsync(string text)
    {
        _cellContextClipboardText = text;
        _hasCellContextClipboard = true;

        try
        {
            await JsRuntime.InvokeVoidAsync("navigator.clipboard.writeText", text);
        }
        catch
        {
            // Clipboard access can be denied on non-HTTPS pages; keep the
            // internal fallback so Paste still works inside the grid.
        }
    }

    private async Task<string?> ReadCellContextClipboardAsync()
    {
        try
        {
            var text = await JsRuntime.InvokeAsync<string>("navigator.clipboard.readText");
            if (text is not null)
                return text;
        }
        catch
        {
            // Fall back to the last value copied/cut from this grid.
        }

        return _hasCellContextClipboard ? _cellContextClipboardText : null;
    }

    private static object? CoerceCellContextText(GridColumn col, string text)
    {
        if (col.Type is ColumnType.CheckBox or ColumnType.Boolean)
        {
            if (bool.TryParse(text, out var boolValue))
                return boolValue;
            if (int.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var intValue))
                return intValue != 0;

            return false;
        }

        return text;
    }

    private static object? GetCellContextDeleteValue(GridColumn col)
    {
        return col.Type is ColumnType.CheckBox or ColumnType.Boolean ? false : "";
    }

    private async Task<bool> CommitCellContextValueAsync(object? newValue)
    {
        if (_cellContextMenuItem is null || _cellContextMenuColumn is null || !CanApplyCellContextEdit)
            return false;

        var item = _cellContextMenuItem;
        var col = _cellContextMenuColumn;
        if (!IsCellEditableForItem(item, col))
            return false;
        if (!await CommitBatchEdit())
            return false;

        var candidateValue = Convert.ToString(newValue, CultureInfo.CurrentCulture) ?? string.Empty;
        if (!TryResolveRequiredEditValue(col, item, candidateValue, out var ctxResolved, out var ctxMessage))
        {
            _validationStatusMessage = ctxMessage;
            var ctxRowIndex = ResolveRowIndex(item, -1);
            if (await TryStartBatchEdit(item, ctxRowIndex, col, selectAllOnStart: true))
            {
                _batchEditValue = candidateValue;
                _batchEditDirty = true;
                _batchEditReplaceOnFirstInput = false;
            }
            await InvokeAsync(StateHasChanged);
            return false;
        }

        newValue = ctxResolved;
        _validationStatusMessage = null;

        if (EventsRef?.OnCellEdit.HasDelegate == true)
        {
            var editArgs = new CellEditArgs<TValue> { Data = item, ColumnName = col.Field };
            await EventsRef.OnCellEdit.InvokeAsync(editArgs);
            if (editArgs.Cancel)
            {
                await InvokeAsync(StateHasChanged);
                return false;
            }
        }

        if (!SetPropertyObjectValue(item, col.Field, newValue))
        {
            await InvokeAsync(StateHasChanged);
            return false;
        }

        LogGridCellSave(col.Field, newValue);

        if (EventsRef?.OnCellSave.HasDelegate == true)
        {
            await EventsRef.OnCellSave.InvokeAsync(new CellSaveArgs<TValue>
            {
                Data = item,
                ColumnName = col.Field,
                Value = newValue
            });
        }

        await EnsureTrailingNewRowIfNeededAsync();
        await InvokeAsync(StateHasChanged);
        return true;
    }

    private async Task<bool> TryHandleCellContextShortcutAsync(KeyboardEventArgs e)
    {
        if (!EnableCellContextMenu || _batchEditItem != null || _isEditing)
            return false;

        var key = e.Key?.ToLowerInvariant() ?? "";
        var modifier = e.CtrlKey || e.MetaKey;

        if (modifier && key == "x")
        {
            if (!TryPrepareActiveCellContext())
                return false;

            await CellContextCutAsync();
            return true;
        }

        if (modifier && key == "c")
        {
            if (!TryPrepareActiveCellContext())
                return false;

            await CellContextCopyAsync();
            return true;
        }

        if (modifier && key == "v")
        {
            if (!TryPrepareActiveCellContext())
                return false;

            await CellContextPasteAsync();
            return true;
        }

        if (!modifier && !e.AltKey && key == "delete")
        {
            if (!TryPrepareActiveCellContext())
                return false;

            await CellContextDeleteAsync();
            return true;
        }

        return false;
    }

    private bool TryPrepareActiveCellContext()
    {
        if (!_activeCell.HasValue)
            return false;

        var col = VisibleColumns.ElementAtOrDefault(_activeCell.Value.CellIndex);
        var item = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
        if (col is null || item is null)
            return false;

        _cellContextMenuItem = item;
        _cellContextMenuColumn = col;
        return true;
    }

    /// <summary>
    /// Commits a pending row-selection type-over when the press lands on
    /// non-cell chrome (header, group rows, empty body space, toolbar): those presses
    /// never reach the cell handlers and don't move focus off the host, so neither
    /// the mousedown commit in <see cref="HandleCellMouseDown"/> nor
    /// <see cref="HandleGridFocusOut"/> fires. Data-cell presses never arrive here —
    /// their TDs stop mousedown propagation. SingleCell grids keep their existing
    /// flow untouched.
    /// </summary>
    private async Task HandleGridHostMouseDown(MouseEventArgs args)
    {
        // Grip presses stop propagation, so any press arriving here starts another gesture.
        _suppressHeaderClickAfterGripPress = false;
        _gripClicks.Reset();

        if (args.Button != 0)
            return;
        if (BatchEditBehavior == GridBatchEditBehavior.SingleCell)
            return;
        if (_batchEditItem != null || _typeAheadBuffer.Length == 0)
            return;
        if (!HasRowSelectionTypeAheadSelection())
            return;

        await CommitPendingRowSelectionTypeAheadAsync(collapseSelection: false);
    }

    private async Task HandleGridMouseUp(MouseEventArgs args)
    {
        _headerPointerFocusPending = false;
        if (_resizingCol != null)
        {
            await EndGridResizeFromBrowserAsync(args.ClientX, args.ClientY);
            return;
        }
        // End the drag on mouseup so the cursor/visual state cannot stay
        // latched if the browser swallows the trailing click. The next click,
        // when it exists, is still swallowed so the selected range survives.
        if (_isDragSelecting || _isCellDragSelecting)
        {
            _suppressNextClickAfterDragSelect = true;
            _suppressNextClickAfterDragSelectUntilUtc = DateTime.UtcNow.AddMilliseconds(350);
            _isDragSelecting = false;
            _dragAnchorRowIndex = null;
            _dragAnchorItem = default;
            ClearCellDragState();
            return;
        }

        _dragAnchorRowIndex = null;
        _dragAnchorItem = default;
        _cellDragAnchor = null;
    }


    private bool CanStartSingleCellColumnDrag(int cellIndex)
    {
        if (!SingleCellColumnMassEditEnabled)
            return false;
        if (SelectionSettingsRef?.Mode != SelectionMode.Cell)
            return false;

        var col = VisibleColumns.ElementAtOrDefault(cellIndex);
        return col != null
            && (col.AllowEditing || col.AllowCellDragSelection)
            && !col.IsPrimaryKey
            && !string.IsNullOrWhiteSpace(col.Field);
    }

    private void SelectSingleCellColumnDragRange(int startRowIndex, int endRowIndex, int cellIndex)
    {
        _selectedCells.Clear();

        foreach (var rangeCell in EnumerateVisibleColumnCellRange(startRowIndex, endRowIndex, cellIndex))
            _selectedCells.Add(rangeCell);
    }

    /// <summary>
    /// Single-column cell range between two RESOLVED (DataSource-index) rows,
    /// walked over the VISIBLE row order instead of the raw DataSource span.
    /// The grid sorts/filters/groups the view only, so two visually adjacent
    /// rows can sit hundreds of positions apart in DataSource order; a raw
    /// min..max loop then swept up every row in between (a 6-row Shift+click or
    /// drag under a sort selected 300 records). Mirrors the row-mode drag and
    /// the keyboard Shift+arrow range, which already walk the visible rows.
    /// Falls back to the raw span only when either end is not in the visible
    /// set (e.g. hidden in a collapsed group), preserving the old behaviour.
    /// </summary>
    private IEnumerable<(int RowIndex, int CellIndex)> EnumerateVisibleColumnCellRange(
        int anchorResolvedRowIndex, int targetResolvedRowIndex, int cellIndex)
    {
        var visible = GetVisibleRowItems();
        var anchorItem = GetItemAtResolvedRowIndex(anchorResolvedRowIndex);
        var targetItem = GetItemAtResolvedRowIndex(targetResolvedRowIndex);
        var anchorVisibleIndex = anchorItem is null ? -1 : visible.IndexOf(anchorItem);
        var targetVisibleIndex = targetItem is null ? -1 : visible.IndexOf(targetItem);

        if (anchorVisibleIndex < 0 || targetVisibleIndex < 0)
        {
            var rawStart = Math.Min(anchorResolvedRowIndex, targetResolvedRowIndex);
            var rawEnd = Math.Max(anchorResolvedRowIndex, targetResolvedRowIndex);
            for (var i = rawStart; i <= rawEnd; i++)
                if (IsCellSelectable(i, cellIndex))
                    yield return (i, cellIndex);
            yield break;
        }

        var start = Math.Min(anchorVisibleIndex, targetVisibleIndex);
        var end = Math.Max(anchorVisibleIndex, targetVisibleIndex);
        for (var i = start; i <= end && i < visible.Count; i++)
        {
            var rowIndex = ResolveRowIndex(visible[i], i);
            if (IsCellSelectable(rowIndex, cellIndex))
                yield return (rowIndex, cellIndex);
        }
    }

    private bool ConsumeDragSelectClickSuppression()
    {
        if (!_suppressNextClickAfterDragSelect && !_isDragSelecting && !_isCellDragSelecting)
            return false;

        if (_suppressNextClickAfterDragSelect
            && !_isDragSelecting
            && !_isCellDragSelecting
            && DateTime.UtcNow > _suppressNextClickAfterDragSelectUntilUtc)
        {
            _suppressNextClickAfterDragSelect = false;
            _suppressNextClickAfterDragSelectUntilUtc = DateTime.MinValue;
            return false;
        }

        _suppressNextClickAfterDragSelect = false;
        _suppressNextClickAfterDragSelectUntilUtc = DateTime.MinValue;
        _isDragSelecting = false;
        _dragAnchorRowIndex = null;
        _dragAnchorItem = default;
        ClearCellDragState();
        ClearMouseDownClosedDropdownOpenSuppression();
        return true;
    }

    private void ClearCellDragState()
    {
        _cellDragAnchor = null;
        _isCellDragSelecting = false;
    }

    private void RememberKeyboardNavigationSource(TValue item, int rowIndex, int cellIndex)
    {
        _lastKeyboardNavigationItem = item;
        _lastKeyboardNavigationRowIndex = ResolveRowIndex(item, rowIndex);
        _lastKeyboardNavigationCellIndex = cellIndex;
        _hasLastKeyboardNavigationSource = true;
    }

    private void ClearKeyboardNavigationSource()
    {
        _lastKeyboardNavigationItem = default;
        _lastKeyboardNavigationRowIndex = -1;
        _lastKeyboardNavigationCellIndex = -1;
        _hasLastKeyboardNavigationSource = false;
    }

    private void ClearKeyboardRangeSelectionAnchor()
    {
        _keyboardRangeAnchorItem = default;
        _keyboardRangeAnchorCellIndex = -1;
    }

    private void CaptureRowSelectionTypeAheadTarget(int cellIndex)
    {
        var col = VisibleColumns.ElementAtOrDefault(cellIndex);
        var field = CanReceiveTypeAhead(col)
            || (ShowRowSelectionEditColumnCue && CanUseAsRowSelectionEditCueTarget(col))
                ? col!.Field
                : null;

        _rowSelectionTypeAheadTargetCaptured = true;
        if (!string.Equals(_rowSelectionTypeAheadTargetField, field, StringComparison.OrdinalIgnoreCase))
        {
            _rowSelectionTypeAheadTargetField = field;
            ClearTypeAheadBuffer();
        }
    }

    private void ResetRowSelectionTypeAheadTarget()
    {
        _rowSelectionTypeAheadTargetCaptured = false;
        _rowSelectionTypeAheadTargetField = null;
    }

    private bool CanReceiveTypeAhead(GridColumn? col)
    {
        return col != null
            && !string.IsNullOrWhiteSpace(col.Field)
            && col.AllowEditing
            && !col.IsPrimaryKey
            && col.Type != ColumnType.CheckBox
            && EditSettingsRef?.AllowEditing != false;
    }

    private bool CanUseAsRowSelectionEditCueTarget(GridColumn? col)
    {
        return col != null
            && !string.IsNullOrWhiteSpace(col.Field)
            && !col.IsPrimaryKey
            && (col.AllowEditing || col.AllowCellDragSelection)
            && EditSettingsRef?.AllowEditing != false;
    }

    private string? ResolveRowSelectionEditCueTargetField()
    {
        if (_rowSelectionTypeAheadTargetCaptured)
            return _rowSelectionTypeAheadTargetField;

        if (_activeCell.HasValue)
        {
            var activeCol = VisibleColumns.ElementAtOrDefault(_activeCell.Value.CellIndex);
            if (CanUseAsRowSelectionEditCueTarget(activeCol))
                return activeCol!.Field;
        }

        if (_lastSelectedCell.HasValue)
        {
            var lastCol = VisibleColumns.ElementAtOrDefault(_lastSelectedCell.Value.CellIndex);
            if (CanUseAsRowSelectionEditCueTarget(lastCol))
                return lastCol!.Field;
        }

        return null;
    }

    private bool ShouldShowRowSelectionEditColumnCue(TValue item, GridColumn column)
    {
        if (!ShowRowSelectionEditColumnCue
            || SelectionSettingsRef?.Mode == SelectionMode.Cell
            || _selectedItems.Count <= 1
            || !_selectedItems.Contains(item)
            || !CanUseAsRowSelectionEditCueTarget(column))
        {
            return false;
        }

        var targetField = ResolveRowSelectionEditCueTargetField();
        return !string.IsNullOrWhiteSpace(targetField)
            && string.Equals(column.Field, targetField, StringComparison.OrdinalIgnoreCase);
    }

    private void ClearTypeAheadBuffer()
    {
        if (_typeAheadBuffer.Length == 0)
            return;

        _typeAheadBuffer = "";
        _ = NotifyTypeAheadChangedAsync();
    }

    /// <summary>
    /// Lazy-imports grid-control.js (if not already loaded) and invokes
    /// <c>clearTextSelection</c> to drop any document-level Selection
    /// ranges. The CSS rule <c>user-select: none</c> on the grid body
    /// stops most accidental selections from forming in the first place;
    /// this is the cleanup path for the ones that slip through.
    /// </summary>
    private async Task ClearGridTextSelectionAsync()
    {
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("clearTextSelection");
        }
        catch (Exception)
        {
            // Best-effort — if interop fails the worst case is the user
            // sees a stray selection until their next click; not worth
            // surfacing.
        }
    }

    /// <summary>
    /// Prevents browser-native Tab from racing ahead of Blazor's grid
    /// navigation while focus is inside a data cell/editor. Text entry stays
    /// native; only Tab is trapped client-side.
    /// </summary>
    private async Task EnsureGridKeyboardTrapRegisteredAsync()
    {
        if (_gridKeyboardTrapRegistered) return;
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("registerGridKeyboardTrap", _gridHostElement);
            _gridKeyboardTrapRegistered = true;
        }
        catch (Exception)
        {
            // Best-effort — without this, Blazor navigation still runs but the
            // browser may also move focus to the next tabbable element.
        }
    }

    private async Task EnsureGridScrollSyncRegisteredAsync()
    {
        if (_gridScrollSyncRegistered) return;
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("registerGridScrollSync", _gridHostElement);
            _gridScrollSyncRegistered = true;
        }
        catch (Exception)
        {
            // Best-effort. Native body scrolling still works if the helper is
            // unavailable; only header/body horizontal sync is affected.
        }
    }

    /// <summary>
    /// Installs a custom, compact drag image for header reordering so the
    /// browser's full-cell ghost doesn't occlude drop indicators.
    /// </summary>
    private async Task EnsureHeaderDragPreviewRegisteredAsync()
    {
        if (_headerDragPreviewRegistered) return;
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("registerHeaderDragPreview", _gridHostElement);
            _headerDragPreviewRegistered = true;
        }
        catch (Exception)
        {
            // Best-effort — if this fails, drag still works with default
            // browser ghost image; we'll retry on the next render.
        }
    }

    /// <summary>
    /// Installs browser-side edge auto-scroll for spreadsheet-style row
    /// drag selection. Blazor row selection still owns the selected state;
    /// JS only scrolls the viewport and nudges the row mouseenter path when
    /// scrolling moves new rows under a stationary pointer.
    /// </summary>
    private async Task EnsureRowDragSelectionAutoScrollRegisteredAsync()
    {
        if (_rowDragSelectionAutoScrollRegistered) return;
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            _gridDotNetRef ??= DotNetObjectReference.Create(this);
            await _gridJsModule.InvokeVoidAsync("registerRowDragSelectionAutoScroll", _gridHostElement, _gridDotNetRef);
            _rowDragSelectionAutoScrollRegistered = true;
        }
        catch (Exception)
        {
            // Best-effort — normal drag-select still works without edge
            // auto-scroll; we'll retry on the next render.
        }
    }

    /// <summary>
    /// Adds a short-lived CSS class while the grid's vertical scroller is active.
    /// Used by legacy scrollbar chrome so arrow buttons are not permanently visible.
    /// </summary>
    private async Task EnsureScrollbarActivityRegisteredAsync()
    {
        if (_scrollbarActivityRegistered) return;
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("registerScrollbarActivity", _gridHostElement);
            _scrollbarActivityRegistered = true;
        }
        catch (Exception)
        {
            // Best-effort visual polish; scrolling itself remains native.
        }
    }

    private async Task EnsureFilterPopupDragRegisteredAsync()
    {
        if (_filterPopupField == null)
        {
            _filterPopupDragRegistered = false;
            return;
        }
        if (_filterPopupDragRegistered) return;
        // Claimed before the call: a render that lands while it is in flight
        // (the open renders twice) must not register again.
        _filterPopupDragRegistered = true;
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("registerFilterPopupDrag", _gridHostElement);
        }
        catch (Exception)
        {
            // Best-effort; the filter remains usable even if it cannot be dragged.
            _filterPopupDragRegistered = false;
        }
    }

    private async Task ClampMenuIntoViewportAsync(ElementReference menu)
    {
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("clampMenuIntoViewport", menu);
        }
        catch
        {
        }
    }

    private async Task RegisterDragSelectionCaptureAsync(string mode, int anchorVisibleIndex, string? anchorField)
    {
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            _gridDotNetRef ??= DotNetObjectReference.Create(this);
            await _gridJsModule.InvokeVoidAsync("registerGridDragSelection",
                _gridHostElement, _gridDotNetRef, mode, anchorVisibleIndex, anchorField ?? "");
        }
        catch
        {
        }
    }

    [JSInvokable]
    public async Task ContinueCellDragSelectionFromBrowserAsync(int visibleRowIndex)
    {
        var anchor = _cellDragAnchor;
        if (anchor == null) return;

        var visible = GetVisibleRowItems();
        if (visibleRowIndex < 0 || visibleRowIndex >= visible.Count) return;

        var resolvedRowIndex = ResolveRowIndex(visible[visibleRowIndex], visibleRowIndex);
        _isCellDragSelecting = true;
        SelectSingleCellColumnDragRange(anchor.Value.RowIndex, resolvedRowIndex, anchor.Value.CellIndex);
        await InvokeAsync(StateHasChanged);
        await NotifySelectionChangedAsync(GridSelectionChangeSource.MouseDrag);
    }

    [JSInvokable]
    public async Task EndDragSelectionFromBrowserAsync(string mode, int finalVisibleIndex, bool moved)
    {
        var isRow = string.Equals(mode, "row", StringComparison.Ordinal);

        if (!moved)
        {
            // Plain click: the click event does the selecting; just disarm.
            // The anchor preview stays painted until the CLICK's authoritative
            // render lands (OnAfterRenderAsync clears it) — clearing here would
            // flash the row back to unselected for a round trip on slow links.
            if (isRow)
            {
                _dragAnchorItem = default;
                _dragAnchorRowIndex = null;
                _isDragSelecting = false;
            }
            else
            {
                ClearCellDragState();
            }
            _dragPreviewClearPending = true;
            // Force the render that consumes the pending flag: the click's own
            // render can land BEFORE this call arrives, and with no later
            // render the press paint would sit until the JS safety net.
            // EXCEPT while a batch editor is mounting — the extra render
            // consumes the dropdown's one-shot OpenOnRender before its first
            // paint, so the list mounts closed (its own render will sweep).
            if (_batchEditItem == null && !_batchDropdownOpenOnRender)
                await InvokeAsync(StateHasChanged);
            return;
        }

        var visible = GetVisibleRowItems();
        if (visible.Count == 0)
        {
            await ClearDragPreviewAsync();
            return;
        }
        finalVisibleIndex = Math.Clamp(finalVisibleIndex, 0, visible.Count - 1);
        GridServerOptimizationDiagnostics.DragSelectionCommits++;

        // Arm the preview-clear BEFORE the selection render below, so that
        // render's OnAfterRender performs the handoff — arming afterwards
        // could leave the preview stuck if no further render follows.
        _dragPreviewClearPending = true;

        if (isRow && _dragAnchorItem != null)
        {
            var anchorIdx = _dragAnchorRowIndex ?? finalVisibleIndex;
            var item = visible[finalVisibleIndex];
            var targetIdx = ResolveRowIndex(item, finalVisibleIndex);
            // One range computation, one render, one SelectionChanged.
            await ContinueRowDragSelectionAsync(item, targetIdx);
            if (_selectedItems.Count > 1)
            {
                RecordGridDragGraph(
                    subKind: "RowRangeSelect",
                    sourceLabel: $"Row {anchorIdx}",
                    targetLabel: $"Row {targetIdx}",
                    selectedRows: _selectedItems.Count,
                    dragSpanRows: Math.Abs(targetIdx - anchorIdx) + 1);
            }
        }
        else if (!isRow && _cellDragAnchor.HasValue)
        {
            var anchor = _cellDragAnchor.Value;
            var resolved = ResolveRowIndex(visible[finalVisibleIndex], finalVisibleIndex);
            var dragColField = VisibleColumns.ElementAtOrDefault(anchor.CellIndex)?.Field;
            _isCellDragSelecting = true;
            SelectSingleCellColumnDragRange(anchor.RowIndex, resolved, anchor.CellIndex);
            _lastSelectedCell = anchor;
            await InvokeAsync(StateHasChanged);
            await NotifySelectionChangedAsync(GridSelectionChangeSource.MouseDrag);
            if (_selectedCells.Count > 1)
            {
                RecordGridDragGraph(
                    subKind: "CellRangeSelect",
                    sourceLabel: $"{dragColField ?? "Cell"}[{anchor.RowIndex}]",
                    targetLabel: $"{dragColField ?? "Cell"}[{resolved}]",
                    selectedCells: _selectedCells.Count,
                    dragSpanRows: Math.Abs(resolved - anchor.RowIndex) + 1,
                    sourceField: dragColField);
            }
        }

        _suppressNextClickAfterDragSelect = true;
        _suppressNextClickAfterDragSelectUntilUtc = DateTime.UtcNow.AddMilliseconds(350);
        _isDragSelecting = false;
        _dragAnchorRowIndex = null;
        _dragAnchorItem = default;
        ClearCellDragState();
    }

    private bool _dragPreviewClearPending;
    private bool _instantFeedbackRegistered;

    private async Task ClearDragPreviewAsync()
    {
        try
        {
            if (_gridJsModule != null)
                await _gridJsModule.InvokeVoidAsync("clearGridDragPreview", _gridHostElement);
        }
        catch
        {
        }
    }

    private bool _clientNavPreviewRegistered;

    private async Task EnsureClientNavigationPreviewRegisteredAsync()
    {
        if (_clientNavPreviewRegistered || !UseClientNavigationPreview)
            return;
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            _windowSelfRef ??= DotNetObjectReference.Create(this);
            await _gridJsModule.InvokeVoidAsync("registerClientNavigationPreview", _gridHostElement, _windowSelfRef);
            _clientNavPreviewRegistered = true;
        }
        catch
        {
        }
    }

    /// <summary>Lands a client-previewed navigation position (see
    /// registerClientNavigationPreview) as the real active cell in one render.
    /// The cell index arrives in DOM coordinates — handle columns included.
    /// Returns whether the position was adopted: a <c>false</c> tells the
    /// client no settle render is coming, so it releases its preview paints
    /// immediately instead of waiting to observe one.</summary>
    [JSInvokable]
    public async Task<bool> SyncActiveCellFromClientNavigationAsync(int absoluteRowIndex, int domCellIndex, bool requestRender = true)
    {
        if (!UseClientNavigationPreview || _batchEditItem != null || _isEditing)
            return false;

        if (requestRender)
            GridServerOptimizationDiagnostics.ClientNavigationFinalSyncs++;
        else
            GridServerOptimizationDiagnostics.ClientNavigationSilentSyncs++;

        // Match the body renderer: local indices are relative to the current
        // sorted/filtered page; provider indices include the window offset.
        var rows = GetPassFlatRows();
        var displayRowIndex = absoluteRowIndex - (UsesItemsProvider ? _providerWindowStart : 0);
        if (displayRowIndex < 0 || displayRowIndex >= rows.Count)
            return false;
        var item = rows[displayRowIndex];

        var handleOffset = (ShowRowReorderColumn ? 1 : 0) + (ShowRowSelectorHandleColumn ? 1 : 0);
        if (ShowCheckboxColumn && domCellIndex == handleOffset)
            return await ActivateRowSelectionCellAsync(item,
                ResolveRowIndex(item, absoluteRowIndex), requestRender);
        handleOffset += (ShowCheckboxColumn ? 1 : 0) + (ShowDetailExpandColumn ? 1 : 0)
            + GroupedPlaceholderCount;
        var columns = VisibleColumns.ToList();
        var cellIndex = domCellIndex - handleOffset;
        if (cellIndex < 0 || cellIndex >= columns.Count)
            return false;

        var column = columns[cellIndex];
        if (!IsKeyboardNavigationTargetColumn(column))
            return false;

        // Mid-hold catch-up syncs pass requestRender:false — the server adopts
        // the position silently and only the settle sync paints, so checkpoint
        // renders can never repaint a row behind the client cursor.
        var adopted = await TryActivateKeyboardEditTargetAsync(
            item,
            ResolveRowIndex(item, absoluteRowIndex),
            cellIndex,
            column,
            allowSelectionOnly: true,
            requestRender: requestRender);
        // A silent sync must not leave the active-cell reveal armed: the
        // client already scrolled its preview into view, and the next render
        // from ANY cause (a row-windowing scroll render mid-hold) would
        // execute the stale reveal and yank the viewport back to this
        // lagging checkpoint position — the visible "cursor jumps back".
        if (!requestRender)
            _pendingActiveCellScrollIntoView = false;
        return adopted;
    }

    // Standing client-side binding: the pressed row highlights in the SAME
    // frame as the pointerdown, before any server round trip — so the row
    // paints first and the active-cell cue (server render) follows. Rows in
    // Multiple selection mode only; JS itself skips modifier presses and
    // in-cell editors.
    private async Task EnsureInstantSelectionFeedbackRegisteredAsync()
    {
        if (_instantFeedbackRegistered)
            return;
        if (!AllowSelection)
            return;
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            _gridDotNetRef ??= DotNetObjectReference.Create(this);
            await _gridJsModule.InvokeVoidAsync("registerGridInstantSelectionFeedback", _gridHostElement,
                SelectionSettingsRef?.Mode == SelectionMode.Cell, _gridDotNetRef);
            _instantFeedbackRegistered = true;
        }
        catch
        {
        }
    }

    [JSInvokable]
    public async Task ContinueRowDragSelectionFromBrowserAsync(int visibleRowIndex)
    {
        if (_dragAnchorItem == null) return;

        var visible = GetVisibleRowItems();
        if (visibleRowIndex < 0 || visibleRowIndex >= visible.Count) return;

        var item = visible[visibleRowIndex];
        await ContinueRowDragSelectionAsync(item, ResolveRowIndex(item, visibleRowIndex));
    }

    private async Task ContinueRowDragSelectionAsync(TValue item, int rowIndex)
    {
        var anchorItem = _dragAnchorItem;
        if (anchorItem == null) return;

        // Range is computed against the VISIBLE row order, not raw
        // DataSource indices. With grouping/sorting enabled the gap
        // between anchor.DataSourceIndex and current.DataSourceIndex can
        // span hundreds of rows that are hidden in collapsed groups or
        // belong to other groups — selecting them all reads as a wildly
        // inflated count for what looks like a small drag.
        var visible = GetVisibleRowItems();
        var anchorIdx = visible.IndexOf(anchorItem);
        var currentIdx = visible.IndexOf(item);
        if (anchorIdx < 0 || currentIdx < 0) return;

        if (anchorIdx == currentIdx && !_isDragSelecting)
        {
            // Still on the anchor row — not yet a drag.
            return;
        }

        _isDragSelecting = true;

        var start = Math.Min(anchorIdx, currentIdx);
        var end = Math.Max(anchorIdx, currentIdx);

        _selectedItems.Clear();
        for (var i = start; i <= end && i < visible.Count; i++)
        {
            _selectedItems.Add(visible[i]);
        }
        _lastSelectedItem = item;
        _lastSelectedRowIndex = ResolveRowIndex(item, rowIndex);

        // Don't fire RowSelected for every row crossed — that would flood
        // user code with one callback per mousemove. The trailing click
        // doesn't fire RowSelected either (we early-return). Hosts that
        // need to react to drag-select progress (e.g. live count labels)
        // subscribe to SelectionChanged, which fires once per drag-extend
        // with the current count — already the natural per-mousemove
        // cadence so it's safe.

        await InvokeAsync(StateHasChanged);
        await NotifySelectionChangedAsync(GridSelectionChangeSource.MouseDrag);
    }

    private async Task HandleRowDblClick(TValue item, int rowIndex)
    {
        await InvokeRecordDoubleClickAsync(item, rowIndex);

        // Batch mode has no row editor: cell-level dblclick handlers own batch
        // edit entry (and stop propagation), so a dblclick reaching the ROW is
        // one on a non-editable cell. StartEdit would only strand _isEditing —
        // an invisible flag in Batch mode that vetoes keyboard navigation.
        if (EditSettingsRef?.AllowEditing == true
            && EditSettingsRef.AllowEditOnDblClick
            && EditSettingsRef.Mode != EditMode.Batch)
        {
            await StartEdit(item, rowIndex);
        }
    }

    private async Task InvokeRecordDoubleClickAsync(TValue item, int rowIndex)
    {
        LogGridAction("RowDoubleClicked", $"Row {rowIndex}");
        if (EventsRef?.OnRecordDoubleClick.HasDelegate == true)
            await EventsRef.OnRecordDoubleClick.InvokeAsync(new CellClickEventArgs<TValue> { Data = item, RowIndex = rowIndex });
    }

    private bool ShouldHandleCellDoubleClick(GridColumn col)
    {
        return EventsRef?.OnRecordDoubleClick.HasDelegate == true
            || (col.ShowEditButton
                && col.OpenEditButtonOnDoubleClick
                && EventsRef?.OnEditButtonClick.HasDelegate == true
                && !string.IsNullOrEmpty(col.Field))
            || IsBatchDoubleClickEditCell(col);
    }

    private bool IsBatchDoubleClickEditCell(GridColumn col)
    {
        return EditSettingsRef?.Mode == EditMode.Batch
            && EditSettingsRef.AllowEditOnDblClick
            && col.AllowEditing
            && !col.IsPrimaryKey
            && !string.IsNullOrEmpty(col.Field);
    }

    private async Task HandleCellDblClick(TValue item, int rowIndex, GridColumn col, MouseEventArgs args)
    {
        _pendingActiveCellScrollIntoView = false;
        // Not gated on IsCellSelectable: a double-click is not a selection, and the
        // consumer's OnRecordDoubleClick fires only on columns that do NOT open an
        // editor — the very cells a selection predicate blocks. Editing stays gated
        // by CellEditablePredicate inside the editor branch below.
        var resolvedRowIndex = ResolveRowIndex(item, rowIndex);

        if (IsBatchDoubleClickEditCell(col))
        {
            // Owner editor spec 2026-07-24:
            //   • FIRST double-click on a cell → caret at the clicked character.
            //     The gesture's first click already opened the editor (select-all,
            //     via the single-click path); within the opening-gesture window
            //     convert that selection into a caret at the clicked X.
            //   • A LATER double-click on the already-open editor → select the
            //     ENTIRE cell text (not the browser's default word-select).
            if (!string.IsNullOrWhiteSpace(col.Field) && IsBatchEditing(item, col.Field))
            {
                var withinOpeningGesture =
                    (DateTime.UtcNow - _batchEditStartedUtc).TotalMilliseconds <= BatchEditOpeningGestureMs;

                _pendingBatchEditFocus = true;
                _pendingBatchEditSelectAll = !withinOpeningGesture;                 // 2nd dbl-click = select all
                _pendingBatchEditClientX = withinOpeningGesture ? args.ClientX : null; // 1st dbl-click = caret at click
                await InvokeAsync(StateHasChanged);
                return;
            }

            // Cell not editing yet (e.g. single-click editing disabled for this
            // grid): a direct double-click opens the editor caret-at-click.
            await StartBatchEdit(item, resolvedRowIndex, col, args.ClientX);
            return;
        }

        if (EventsRef?.OnRecordDoubleClick.HasDelegate == true)
        {
            if (AllowSelection
                && SelectionSettingsRef?.Mode != SelectionMode.Cell
                && SelectionSettingsRef?.CheckboxOnly != true)
            {
                await SelectRow(item, resolvedRowIndex);
            }

            LogGridAction("RowDoubleClicked", $"Row {resolvedRowIndex}", col.Field);
            await EventsRef.OnRecordDoubleClick.InvokeAsync(new CellClickEventArgs<TValue>
            {
                Data = item,
                RowIndex = resolvedRowIndex,
                Column = col.Field ?? string.Empty
            });
            return;
        }

        if (col.ShowEditButton
            && col.OpenEditButtonOnDoubleClick
            && EventsRef?.OnEditButtonClick.HasDelegate == true
            && !string.IsNullOrEmpty(col.Field))
        {
            // Same gate as the button's own render and the Enter-key path: a row the host
            // refuses through ShowEditButtonPredicate has no button, so a double-click on it
            // must not open the picker either.
            if (!ShouldShowEditButtonForItem(col, item))
                return;
            await HandleEditButtonClick(item, col);
            return;
        }
    }

    private async Task SelectRow(TValue item, int rowIndex, MouseEventArgs? mouseArgs = null)
    {
        _focusedGroupPath = null;
        var selType = SelectionSettingsRef?.Type ?? SelectionType.Single;
        // SelectionSettings.ModifierKeysExtendSelection=false: a Single grid keeps one row,
        // so a modifier click is treated as a plain click.
        var modifiersExtend = selType == SelectionType.Multiple
            || SelectionSettingsRef?.ModifierKeysExtendSelection != false;
        var isCtrl = modifiersExtend && (mouseArgs?.CtrlKey == true || mouseArgs?.MetaKey == true);
        var isShift = modifiersExtend && mouseArgs?.ShiftKey == true;

        if (EventsRef?.RowSelecting.HasDelegate == true)
        {
            var args = new RowSelectEventArgs<TValue> { Data = item, RowIndex = rowIndex };
            await EventsRef.RowSelecting.InvokeAsync(args);
            if (args.Cancel) return;
        }

        if (selType == SelectionType.Single && !isCtrl && !isShift)
        {
            _selectedItems.Clear();
            _selectedItems.Add(item);
        }
        else if (selType == SelectionType.Multiple || isCtrl || isShift)
        {
            if (!isCtrl && !isShift && selType == SelectionType.Multiple)
            {
                // Plain click (no modifiers) in Multiple mode. Match the
                // desktop convention: a bare click always collapses to
                // exactly the clicked row. A second click event for the same
                // physical click, or the second click in a double-click, must
                // remain idempotent instead of clearing the selection.
                _selectedItems.Clear();
                _selectedItems.Add(item);
            }
            else if (isShift && _lastSelectedItem != null)
            {
                // Range selection — anchor and current resolved against the
                // VISIBLE row order (PagedData when ungrouped, GroupedData
                // walked with collapsed groups skipped). Using DataSource
                // indices here was wrong for the same reason it was wrong
                // for drag-select: hidden / grouped-but-not-shown rows
                // between anchor and current would be added to the set,
                // making "Shift-click two adjacent visible rows" select
                // hundreds of underlying records.
                var visible = GetVisibleRowItems();
                var anchorIdx = visible.IndexOf(_lastSelectedItem);
                var currentIdx = visible.IndexOf(item);
                if (anchorIdx >= 0 && currentIdx >= 0)
                {
                    var start = Math.Min(anchorIdx, currentIdx);
                    var end = Math.Max(anchorIdx, currentIdx);

                    if (!isCtrl) _selectedItems.Clear();

                    for (var i = start; i <= end && i < visible.Count; i++)
                    {
                        _selectedItems.Add(visible[i]);
                    }
                }
            }
            else if (isCtrl)
            {
                // Toggle single item
                if (!_selectedItems.Remove(item))
                    _selectedItems.Add(item);
            }
            else
            {
                _selectedItems.Clear();
                _selectedItems.Add(item);
            }
        }

        _lastSelectedItem = item;
        _lastSelectedRowIndex = ResolveRowIndex(item, rowIndex);

        if (EventsRef?.RowSelected.HasDelegate == true)
            await EventsRef.RowSelected.InvokeAsync(new RowSelectEventArgs<TValue> { Data = item, RowIndex = rowIndex });
        var source = mouseArgs != null
            ? GridSelectionChangeSource.Pointer
            : GridSelectionChangeSource.Programmatic;
        await NotifySelectionChangedAsync(source);
    }

    private bool CanStartRowReorder(TValue item) =>
        ShowRowReorderColumn && (RowReorderPredicate?.Invoke(item) ?? true);

    private bool CanShowRowSelectorHandle(TValue item)
    {
        if (!ShowRowSelectorHandleColumn)
            return false;

        if (RowSelectorHandlePredicate == null)
            return true;

        try
        {
            return RowSelectorHandlePredicate.Invoke(item);
        }
        catch
        {
            return false;
        }
    }

    private bool IsRowSelectorHandleEmphasized(TValue item)
    {
        if (RowSelectorHandleEmphasisPredicate == null)
            return false;

        try
        {
            return RowSelectorHandleEmphasisPredicate.Invoke(item);
        }
        catch
        {
            return false;
        }
    }

    private string RowSelectorHandleShapeClass =>
        RowSelectorHandleShape switch
        {
            GridRowSelectorHandleShape.Button => "button",
            GridRowSelectorHandleShape.CheckBox => "checkbox",
            _ => "half-button"
        };

    private string GetRowSelectorHandleStyle(bool isSelected, bool isEmphasized)
    {
        var background = isSelected
            ? "linear-gradient(#c9d9ec,#8fb0d4)"
            : isEmphasized
                ? "linear-gradient(#eeeeee,#c9c9c9)"
                : "linear-gradient(#f5f5f5,#d8d8d8)";
        var borderColor = isSelected ? "#4f79a7" : isEmphasized ? "#707070" : "#8f8f8f";
        var width = RowSelectorHandleShape switch
        {
            GridRowSelectorHandleShape.Button => "14px",
            GridRowSelectorHandleShape.CheckBox => "13px",
            _ => "10px"
        };
        var height = RowSelectorHandleShape == GridRowSelectorHandleShape.CheckBox ? "13px" : "12px";
        var borderLeft = RowSelectorHandleShape == GridRowSelectorHandleShape.HalfButton ? "border-left:none;" : "";
        var radius = RowSelectorHandleShape switch
        {
            GridRowSelectorHandleShape.HalfButton => "0 2px 2px 0",
            GridRowSelectorHandleShape.CheckBox => "0",
            _ => "1px"
        };
        var boxShadow = RowSelectorHandleShape == GridRowSelectorHandleShape.CheckBox ? "none" : "inset 1px 1px 0 #fff";
        var resolvedBackground = RowSelectorHandleShape == GridRowSelectorHandleShape.CheckBox && !isSelected && !isEmphasized
            ? "#fff"
            : background;

        return "display:inline-flex;align-items:center;justify-content:center;"
            + $"width:{width};height:{height};margin:0;padding:0;border:1px solid {borderColor};"
            + borderLeft
            + $"border-radius:{radius};background:{resolvedBackground};box-shadow:{boxShadow};"
            + "cursor:pointer;vertical-align:middle;appearance:none;-webkit-appearance:none;";
    }

    private string GetRowSelectorHandleMarkStyle(bool isSelected)
    {
        if (!isSelected || RowSelectorHandleShape != GridRowSelectorHandleShape.CheckBox)
            return string.Empty;

        return "width:4px;height:8px;border:solid #000;border-width:0 2px 2px 0;transform:rotate(45deg);";
    }

    private async Task HandleRowSelectorHandleClick(TValue item, int rowIndex, MouseEventArgs args)
    {
        if (!await CommitBatchEdit())
            return;
        ClearKeyboardNavigationSource();
        if (!args.ShiftKey)
            ClearKeyboardRangeSelectionAnchor();

        _selectedCells.Clear();
        _activeCell = null;
        _cellDragAnchor = null;
        _dragAnchorRowIndex = null;
        _dragAnchorItem = default;
        _isDragSelecting = false;
        _suppressNextClickAfterDragSelect = false;
        _isCellDragSelecting = false;

        if (!AllowSelection)
            return;

        await SelectRow(item, rowIndex, args);
        await FocusGridHostAsync();
        await InvokeAsync(StateHasChanged);
    }

    private async Task StartRowReorderDrag(TValue item, int rowIndex, DragEventArgs _)
    {
        if (!CanStartRowReorder(item))
            return;

        if (!await CommitBatchEdit())
            return;
        ClearTypeSearchBuffer();
        ClearCellDragState();
        _selectedCells.Clear();
        _activeCell = null;
        _lastSelectedCell = null;

        _isRowReorderDragging = true;
        _rowReorderDragItem = item;
        _rowReorderDragSourceIndex = ResolveRowIndex(item, rowIndex);
        _rowReorderDragTargetIndex = _rowReorderDragSourceIndex;
        _isDragSelecting = false;
        _suppressNextClickAfterDragSelect = false;
        _isCellDragSelecting = false;
    }

    private void HandleRowReorderDragOver(TValue item, int rowIndex, DragEventArgs _)
    {
        if (!_isRowReorderDragging || _rowReorderDragItem == null)
            return;

        _rowReorderDragTargetIndex = ResolveRowIndex(item, rowIndex);
    }

    private async Task HandleRowReorderDrop(TValue targetItem, int targetRowIndex, DragEventArgs _)
    {
        if (!_isRowReorderDragging || _rowReorderDragItem == null)
        {
            EndRowReorderDrag();
            return;
        }

        var sourceItem = _rowReorderDragItem;
        var oldIndex = _rowReorderDragSourceIndex;
        var targetIndex = ResolveRowIndex(targetItem, targetRowIndex);
        var newIndex = ComputeRowReorderInsertIndex(sourceItem, targetItem, oldIndex, targetIndex);

        if (oldIndex < 0
            || newIndex < 0
            || EqualityComparer<TValue>.Default.Equals(sourceItem, targetItem))
        {
            EndRowReorderDrag();
            return;
        }

        var args = new RowReorderEventArgs<TValue>
        {
            Data = sourceItem,
            TargetData = targetItem,
            OldIndex = oldIndex,
            NewIndex = newIndex
        };

        if (EventsRef?.RowReordering.HasDelegate == true)
            await EventsRef.RowReordering.InvokeAsync(args);
        if (RowReordering.HasDelegate)
            await RowReordering.InvokeAsync(args);
        if (args.Cancel)
        {
            EndRowReorderDrag();
            return;
        }

        TryReorderMutableDataSource(sourceItem, targetItem);
        InvalidateBlazorServerOptimizationCaches();

        var finalIndex = ResolveRowIndex(sourceItem, args.NewIndex);
        if (finalIndex >= 0)
            args.NewIndex = finalIndex;

        _selectedItems.Clear();
        _selectedItems.Add(sourceItem);
        _lastSelectedItem = sourceItem;
        _lastSelectedRowIndex = args.NewIndex;
        if (_activeCell?.RowIndex == oldIndex)
            _activeCell = (args.NewIndex, _activeCell.Value.CellIndex);
        if (_lastSelectedCell?.RowIndex == oldIndex)
            _lastSelectedCell = (args.NewIndex, _lastSelectedCell.Value.CellIndex);

        LogGridAction("RowReordered", $"Row {oldIndex} -> {args.NewIndex}");
        RecordGridDragGraph(
            subKind: "RowReorder",
            sourceLabel: $"Row {oldIndex}",
            targetLabel: $"Row {args.NewIndex}",
            selectedRows: 1,
            dragSpanRows: Math.Abs(args.NewIndex - oldIndex));

        if (EventsRef?.RowReordered.HasDelegate == true)
            await EventsRef.RowReordered.InvokeAsync(args);
        if (RowReordered.HasDelegate)
            await RowReordered.InvokeAsync(args);

        EndRowReorderDrag();
        await NotifySelectionChangedAsync(GridSelectionChangeSource.Pointer);
        await InvokeAsync(StateHasChanged);
    }

    private int ComputeRowReorderInsertIndex(TValue sourceItem, TValue targetItem, int fallbackOldIndex, int fallbackTargetIndex)
    {
        if (DataSource is IList<TValue> list)
        {
            var from = list.IndexOf(sourceItem);
            var to = list.IndexOf(targetItem);
            if (from >= 0 && to >= 0)
                return from < to ? to - 1 : to;
        }

        return fallbackOldIndex < fallbackTargetIndex ? fallbackTargetIndex - 1 : fallbackTargetIndex;
    }

    private void TryReorderMutableDataSource(TValue sourceItem, TValue targetItem)
    {
        if (DataSource is not IList<TValue> list)
            return;

        var from = list.IndexOf(sourceItem);
        var to = list.IndexOf(targetItem);
        if (from < 0 || to < 0 || from == to)
            return;

        list.RemoveAt(from);
        if (from < to)
            to--;
        to = Math.Clamp(to, 0, list.Count);
        list.Insert(to, sourceItem);
    }

    private void EndRowReorderDrag()
    {
        _rowReorderDragItem = default;
        _rowReorderDragSourceIndex = -1;
        _rowReorderDragTargetIndex = -1;
        _isRowReorderDragging = false;
    }

    private async Task HandleCellClick(TValue item, int rowIndex, int cellIndex, MouseEventArgs args)
        => await TrackPointerSelectionAsync(() => HandleCellClickCore(item, rowIndex, cellIndex, args));

    private async Task HandleCellClickCore(TValue item, int rowIndex, int cellIndex, MouseEventArgs args)
    {
        _pendingActiveCellScrollIntoView = false;
        _cellClickHandledForPress = true;
        if (ConsumeKeyActivationClickSuppression())
            return;

        if (_suppressNextPointerSelectionAfterTypeAheadCommit)
        {
            _suppressNextPointerSelectionAfterTypeAheadCommit = false;
            await FocusGridHostAsync();
            await InvokeAsync(StateHasChanged);
            return;
        }

        if (await CommitPendingTypeAheadFromPointerAsync())
            return;

        var resolvedRowIndex = ResolveRowIndex(item, rowIndex);
        var clickedCol = VisibleColumns.ElementAtOrDefault(cellIndex);
        if (!IsCellSelectable(item, clickedCol))
            return;
        ClearTypeSearchBuffer();
        _typeSearchHeaderField = null; // a cell click retargets type-search to that column
        _headerSeedField = null;

        if (ConsumeDragSelectClickSuppression())
        {
            await FocusGridHostAsync();
            await InvokeAsync(StateHasChanged);
            return;
        }

        if (ShouldSuppressRetargetedBatchEditClick(item, clickedCol))
            return;

        var previousActiveCell = _activeCell;
        var activeCellChanged = previousActiveCell?.RowIndex != resolvedRowIndex
            || previousActiveCell?.CellIndex != cellIndex;

        if (BatchEditBehavior == GridBatchEditBehavior.SingleCell
            && activeCellChanged
            && _typeAheadBuffer.Length > 0)
        {
            var preserveSelection = HasSingleCellBulkEditSelection()
                && _selectedCells.Contains((resolvedRowIndex, cellIndex));
            if (await CommitPendingSingleCellTypeAheadAsync() && preserveSelection)
            {
                await FocusGridHostAsync();
                await InvokeAsync(StateHasChanged);
                return;
            }
        }

        SetActiveCell(resolvedRowIndex, cellIndex, preservePointerFill: true);
        MarkPointerFillCell(resolvedRowIndex, cellIndex);
        _cellDragAnchor = null;
        _dragAnchorRowIndex = null;
        _dragAnchorItem = default;
        if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
            _selectedItems.Clear();

        // AllowSelection=false is a cursor-only grid: the click still commits a
        // stray editor, can start an edit (single click, second click on the
        // active cell, checkbox toggle) and focuses the host — only the row
        // and cell SELECTION steps below are skipped.
        var isCtrl = args.CtrlKey || args.MetaKey;
        var isShift = args.ShiftKey;
        var isPlainCellClick = !isCtrl && !isShift;
        var clickedCellWasSelected = SelectionSettingsRef?.Mode == SelectionMode.Cell
            && _selectedCells.Contains((resolvedRowIndex, cellIndex));
        var suppressMouseDownClosedDropdownOpen = ShouldSuppressMouseDownClosedDropdownOpen(item, clickedCol);

        // Determine if the clicked cell is editable (batch mode)
        var isEditableCell = EditSettingsRef?.AllowEditing == true
            && EditSettingsRef.Mode == EditMode.Batch
            && clickedCol != null
            && clickedCol.AllowEditing
            && !clickedCol.IsPrimaryKey
            && !string.IsNullOrEmpty(clickedCol.Field);
        var isOptionListCell = isEditableCell && HasEditOptions(clickedCol, item);
        // Owner standard (2026-07-30): first plain click on a dropdown cell shows
        // the CLOSED editor (arrow); only the next click opens the list. The
        // mousedown leg placed the closed editor and armed the one-shot
        // suppression, so the click that belongs to that same press must not
        // upgrade it to open. A later plain click (no suppression armed) reaches
        // the TryStartBatchEdit re-entry guard and opens. Modifier clicks never
        // start an edit — they extend the multi-select.
        var shouldOpenEditOptionsOnEdit = isOptionListCell
            && clickedCol?.OpenEditOptionsOnEdit == true
            && !SingleCellColumnMassEditEnabled
            && isPlainCellClick
            && !suppressMouseDownClosedDropdownOpen
            // Never upgrade-open a cell whose editor is ALREADY placed. A genuine
            // second press lands on the editor itself (its host swallows the click)
            // and opens via OpenOnClickWhenClosed with the press witness — so a TD
            // click on an editing dropdown cell can only be the SAME press that
            // placed the editor, leaking past the one-shot suppression (e.g. its
            // TTL expired on a cold first edit). Belt-and-braces with that TTL.
            && !(clickedCol != null
                 && !string.IsNullOrEmpty(clickedCol.Field)
                 && IsBatchEditing(item, clickedCol.Field));
        var shouldOpenSelectedCellEditOptionsOnClick = SingleCellColumnMassEditEnabled
            && isOptionListCell
            && clickedCol?.OpenEditOptionsOnEdit == true
            && isPlainCellClick
            && clickedCellWasSelected
            && !suppressMouseDownClosedDropdownOpen;
        var shouldEnterClosedEditOptionsOnClick = SingleCellColumnMassEditEnabled
            && isOptionListCell
            && isPlainCellClick;
        // Two-click dropdown for non-SingleCell (row / plain) grids. A dropdown
        // column that opts OUT of open-on-edit (OpenEditOptionsOnEdit=false)
        // enters the CLOSED editor (arrow + frame) on the first click and opens
        // the list on a second click of the same cell — the desktop-grid feel,
        // instead of the default one-click-opens. Opt-in: columns that keep the
        // default (OpenEditOptionsOnEdit=true) are unchanged, so no existing
        // consumer shifts behavior.
        var isTwoClickDropdownCell = isOptionListCell
            && !SingleCellColumnMassEditEnabled
            && clickedCol?.OpenEditOptionsOnEdit == false
            && isPlainCellClick;
        var reopeningTwoClickDropdown = isTwoClickDropdownCell
            && !string.IsNullOrEmpty(clickedCol!.Field)
            && IsBatchEditing(item, clickedCol.Field);
        var shouldOpenDropdownOnEdit = shouldOpenEditOptionsOnEdit
            || shouldOpenSelectedCellEditOptionsOnClick
            || reopeningTwoClickDropdown;
        var shouldStartEditOnClick = EditOnSingleClick
            || shouldOpenDropdownOnEdit
            || shouldEnterClosedEditOptionsOnClick
            || isTwoClickDropdownCell;
        var useSingleCellBatchBehavior = isEditableCell
            && BatchEditBehavior == GridBatchEditBehavior.SingleCell;
        var clickWillStartBatchEdit = isEditableCell
            && clickedCol?.Type != ColumnType.CheckBox
            && shouldStartEditOnClick;

        // Commit any in-progress batch cell edit when clicking a DIFFERENT cell.
        // (StartBatchEdit also calls CommitBatchEdit internally, but this covers
        // clicks on non-editable cells that wouldn't reach StartBatchEdit.)
        // Guard: re-clicking the cell that is CURRENTLY being batch-edited must
        // NOT commit — committing nulls _batchEditField, which unmounts the
        // in-cell editor (TextBox/DropDownList) subtree on the next render,
        // stealing focus and making the dropdown "open then disappear". Note we
        // can't use activeCellChanged here: HandleCellMouseDown already moved
        // _activeCell to this cell before the click fires, so only the batch-
        // edit target (_batchEditItem/_batchEditField) reliably identifies the
        // cell being edited.
        var clickingActiveEditCell = clickedCol != null
            && !string.IsNullOrEmpty(clickedCol.Field)
            && IsBatchEditing(item, clickedCol.Field);
        if (!clickingActiveEditCell && !clickWillStartBatchEdit)
        {
            if (!await CommitBatchEdit())
                return;
        }
        if (SelectionSettingsRef?.Mode != SelectionMode.Cell)
        {
            // Row-selection grids use _activeCell for the dotted edit cue.
            // Leaving a previous programmatic cell selection behind makes
            // popup/template cells look "stuck" after focus moves elsewhere.
            _selectedCells.Clear();
        }

        // Handle row selection for Row-mode grids.
        // Cell clicks use stopPropagation so the <tr> onclick (HandleRowClick)
        // does NOT fire — we must handle selection here.
        if (SelectionSettingsRef?.Mode != SelectionMode.Cell
            && SelectionSettingsRef?.CheckboxOnly != true)
        {
            var isPlainClick = !args.CtrlKey && !args.MetaKey && !args.ShiftKey;
            // FullMultiSelect preserves a multi-row selection when the user
            // plain-clicks an editable/action cell inside it so bulk-edit
            // stays armed. VBMultiSelect keeps Ctrl/Shift/drag selection but
            // lets a plain click collapse the selection to the clicked row.
            //
            // Modifier-key clicks (Ctrl/Shift) intentionally fall through
            // to SelectRow so range/toggle gestures keep working.
            var isActionCell = clickedCol?.EffectiveTemplate != null
                || clickedCol?.Commands is { Count: > 0 };
            var preserveSelection = BatchEditBehavior == GridBatchEditBehavior.MultiRow
                && SelectionSettingsRef?.MultiSelectBehavior == GridMultiSelectBehavior.FullMultiSelect
                && isPlainClick
                && _selectedItems.Count > 1
                && _selectedItems.Contains(item)
                && (isEditableCell || isActionCell);

            if (!preserveSelection)
            {
                // OnRecordClick is a click event, not a selection step: a cursor-only
                // grid raises it too, as the <tr> path (HandleRowClickCore) does.
                if (EventsRef?.OnRecordClick.HasDelegate == true)
                    await EventsRef.OnRecordClick.InvokeAsync(new CellClickEventArgs<TValue> { Data = item, RowIndex = rowIndex, Column = clickedCol?.Field ?? "" });

                if (AllowSelection)
                    await SelectRow(item, rowIndex, args);
            }
        }

        // Text/numeric cells do not enter edit mode on single click; the click
        // only selects the cell. A typed printable key starts editing and
        // replaces the full value, while double-click opens an in-cell editor at
        // the clicked character. Checkbox cells keep their click-to-toggle path.
        if (isEditableCell && !useSingleCellBatchBehavior && clickedCol?.Type == ColumnType.CheckBox)
        {
            await StartBatchEdit(item, resolvedRowIndex, clickedCol!);
            return;
        }

        if (SelectionSettingsRef?.Mode != SelectionMode.Cell)
        {
            if (isEditableCell && shouldStartEditOnClick && clickedCol?.Type != ColumnType.CheckBox)
            {
                await StartBatchEdit(item, resolvedRowIndex, clickedCol!, args.ClientX, openDropdownOnRender: shouldOpenDropdownOnEdit, selectAllOnStart: true);
                return;
            }

            // VB6 flexEDKbdMouse (opt-in): the press landed on the cell that
            // was already active, so this plain click is the second click of
            // the select-then-edit gesture.
            if (EditSettingsRef?.EditOnActiveCellClick == true
                && isEditableCell
                && isPlainCellClick
                && _pressWasOnAlreadyActiveCell
                && !clickingActiveEditCell
                && clickedCol?.Type != ColumnType.CheckBox)
            {
                await StartBatchEdit(item, resolvedRowIndex, clickedCol!, args.ClientX, selectAllOnStart: true);
                return;
            }

            await FocusGridHostAsync();
            return;
        }

        if (AllowSelection && !await SelectCellFromPointerAsync(item, resolvedRowIndex, cellIndex, isCtrl, isShift))
            return;

        if (isEditableCell && shouldStartEditOnClick && clickedCol?.Type != ColumnType.CheckBox)
        {
            await StartBatchEdit(item, resolvedRowIndex, clickedCol!, args.ClientX, openDropdownOnRender: shouldOpenDropdownOnEdit, selectAllOnStart: true);
            return;
        }

        await FocusGridHostAsync();
    }

    /// <summary>Cell-mode selection for a pointer click on a cell: the
    /// CellSelecting veto, the plain / Ctrl / Shift cell set (or the
    /// one-column mass-edit set), CellSelected and the selection-changed
    /// notice. False when a consumer vetoed the selection.</summary>
    private async Task<bool> SelectCellFromPointerAsync(TValue item, int resolvedRowIndex, int cellIndex, bool isCtrl, bool isShift)
    {
        if (!IsCellSelectable(item, VisibleColumns.ElementAtOrDefault(cellIndex)))
            return false;
        if (EventsRef?.CellSelecting.HasDelegate == true)
        {
            var selectingArgs = new CellSelectingEventArgs<TValue>
            {
                Data = item,
                RowIndex = resolvedRowIndex,
                CellIndex = cellIndex
            };
            await EventsRef.CellSelecting.InvokeAsync(selectingArgs);
            if (selectingArgs.Cancel)
                return false;
        }

        if (SingleCellColumnMassEditEnabled)
        {
            SelectSingleCellColumnMassEditCells(resolvedRowIndex, cellIndex, isCtrl, isShift);
        }
        else
        {
            if (!isCtrl && !isShift)
            {
                _selectedCells.Clear();
            }

            if (isShift && _lastSelectedCell.HasValue && _lastSelectedCell.Value.RowIndex == resolvedRowIndex)
            {
                var start = Math.Min(_lastSelectedCell.Value.CellIndex, cellIndex);
                var end = Math.Max(_lastSelectedCell.Value.CellIndex, cellIndex);
                for (var i = start; i <= end; i++)
                {
                    var cell = (resolvedRowIndex, i);
                    if (IsCellSelectable(resolvedRowIndex, i) && !_selectedCells.Contains(cell))
                        _selectedCells.Add(cell);
                }
            }
            else
            {
                var cell = (resolvedRowIndex, cellIndex);
                if (isCtrl && _selectedCells.Contains(cell))
                    _selectedCells.Remove(cell);
                else if (!_selectedCells.Contains(cell))
                    _selectedCells.Add(cell);
            }
        }

        _lastSelectedCell = (resolvedRowIndex, cellIndex);

        if (EventsRef?.CellSelected.HasDelegate == true)
        {
            var selectedField = VisibleColumns.ElementAtOrDefault(cellIndex)?.Field ?? "";
            var value = GetPropertyValue(item, selectedField);
            await EventsRef.CellSelected.InvokeAsync(new CellSelectEventArgs<TValue>
            {
                Data = item,
                RowIndex = resolvedRowIndex,
                CellIndex = cellIndex,
                CurrentValue = value,
                IsCtrlPressed = isCtrl,
                IsShiftPressed = isShift
            });
        }

        await NotifySelectionChangedAsync(GridSelectionChangeSource.Pointer);
        return true;
    }

    private void SelectSingleCellColumnMassEditCells(int rowIndex, int cellIndex, bool isCtrl, bool isShift)
    {
        if (!IsCellSelectable(rowIndex, cellIndex))
            return;
        var cell = (rowIndex, cellIndex);

        if (!isCtrl && !isShift)
        {
            _selectedCells.Clear();
            _selectedCells.Add(cell);
            return;
        }

        // Mass-edit selections are intentionally one-column only. If the user
        // starts a modifier selection in another column, make that column the
        // new mass-edit column instead of allowing ambiguous multi-column edits.
        if (_selectedCells.Any(c => c.CellIndex != cellIndex))
            _selectedCells.Clear();

        if (isShift && _lastSelectedCell.HasValue && _lastSelectedCell.Value.CellIndex == cellIndex)
        {
            if (!isCtrl)
                _selectedCells.Clear();

            foreach (var rangeCell in EnumerateVisibleColumnCellRange(_lastSelectedCell.Value.RowIndex, rowIndex, cellIndex))
            {
                if (!_selectedCells.Contains(rangeCell))
                    _selectedCells.Add(rangeCell);
            }
            return;
        }

        if (isShift && !isCtrl)
            _selectedCells.Clear();

        if (isCtrl && _selectedCells.Contains(cell))
            _selectedCells.Remove(cell);
        else if (!_selectedCells.Contains(cell))
            _selectedCells.Add(cell);
    }

    private async Task<bool> FocusGridHostAsync()
    {
        try
        {
            // Keyboard focus belongs on the element that exposes role="grid"
            // and its accessible name/counts. The outer host remains the JS
            // lookup root for scrolling, menus and drag behavior.
            await _gridFocusElement.FocusAsync(preventScroll: true);
            return true;
        }
        catch (InvalidOperationException)
        {
            // Focus is best-effort; the grid may have been removed by the host callback.
        }
        catch (JSException)
        {
            // Static assets/circuit teardown should not break row selection.
        }

        return false;
    }

    /// <summary>
    /// Restores keyboard focus to the grid host without changing the current
    /// row/cell selection. Consumers should call this after an external popup,
    /// dialog, or picker closes so Tab/Shift+Tab continues grid navigation
    /// instead of falling back to the browser's page-level tab order.
    /// A grid that holds DOM focus with no active cell is keyboard-dead, so a
    /// cursor is seeded when there is none.
    /// </summary>
    public async Task FocusGridAsync()
    {
        await FocusGridHostAsync();
        if (!_activeCell.HasValue && TrySeedKeyboardActiveCell())
            await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Alias for <see cref="FocusGridAsync"/> that reads naturally at popup
    /// close sites.
    /// </summary>
    public Task ResumeKeyboardNavigationAsync() => FocusGridAsync();

    /// <summary>
    /// Takes the opening focus of a popup that cascaded a
    /// <see cref="PopupFocusScope"/>. DOM focus alone leaves the grid
    /// keyboard-dead — arrows and Enter all start from the active cell — so a
    /// cursor is seeded too, retried on later renders while rows are missing.
    /// </summary>
    private async Task TakePopupKeyboardFocusAsync(bool takeDomFocus)
    {
        _popupFocusTakeDomFocus = takeDomFocus;

        if (takeDomFocus && !_popupFocusHostFocused)
            _popupFocusHostFocused = await FocusGridHostAsync();

        var focusSettled = !takeDomFocus || _popupFocusHostFocused;

        if (_activeCell.HasValue)
        {
            _popupFocusApplied = focusSettled;
            return;
        }

        if (TrySeedKeyboardActiveCell())
        {
            _popupFocusApplied = focusSettled;
            await InvokeAsync(StateHasChanged);
            return;
        }

        // Retry only while the grid is still empty: a grid that has rows and
        // no keyboard-navigable column will never seed.
        _popupFocusApplied = HasAnyData;
    }

    /// <summary>
    /// Sets the keyboard navigation origin only — never selection, so no cell
    /// or row is painted as picked by the user. A revealed/selected row wins
    /// over the first row.
    /// </summary>
    private bool TrySeedKeyboardActiveCell()
    {
        var rows = PagedData as IList<TValue> ?? PagedData.ToList();
        if (rows.Count == 0)
            return false;

        int rowIndex;
        if (_lastSelectedRowIndex is { } lastRowIndex)
            rowIndex = lastRowIndex;
        else if (GetFirstKeyboardSeedRow() is { } firstRow)
            rowIndex = ResolveRowIndex(firstRow, 0);
        else
            return false;
        var item = GetItemAtResolvedRowIndex(rowIndex);
        var columns = VisibleColumns.ToList();
        var cellIndex = FindHeaderSeedCellIndex(columns, item);
        if (cellIndex < 0)
            cellIndex = columns.FindIndex(c =>
                IsKeyboardNavigationTargetColumn(c) && IsCellSelectable(item, c));
        if (cellIndex < 0)
            return false;
        _activeCell = (rowIndex, cellIndex);
        _lastSelectedCell = _activeCell.Value;
        _headerSeedField = null;
        return true;
    }

    // After a header click the cursor starts on that column, or on the nearest one
    // that can hold it on this row (a read-only column cannot), so the seed does not
    // pull the viewport back to column 0.
    private int FindHeaderSeedCellIndex(List<GridColumn> columns, TValue? item)
    {
        if (_headerSeedField == null)
            return -1;
        var origin = columns.FindIndex(c =>
            string.Equals(c.Field, _headerSeedField, StringComparison.OrdinalIgnoreCase));
        if (origin < 0)
            return -1;

        bool CanSeed(int index) =>
            index >= 0 && index < columns.Count
            && IsKeyboardNavigationTargetColumn(columns[index]) && IsCellSelectable(item, columns[index]);

        for (var distance = 0; distance < columns.Count; distance++)
        {
            if (CanSeed(origin - distance))
                return origin - distance;
            if (distance > 0 && CanSeed(origin + distance))
                return origin + distance;
        }
        return -1;
    }

    // The first row on screen. Grouping orders rows by group and hides those in
    // collapsed groups, so PagedData's first item can be elsewhere or hidden.
    private TValue? GetFirstKeyboardSeedRow() =>
        _groupDescriptors.Count == 0
            ? PagedData.FirstOrDefault()
            : GetKeyboardNavigationRowItems().FirstOrDefault();

    private void SetActiveCell(int rowIndex, int cellIndex, bool preservePointerFill = false)
    {
        if (!IsCellSelectable(rowIndex, cellIndex))
            return;
        var col = VisibleColumns.ElementAtOrDefault(cellIndex);
        _activeCell = col != null || (ShowCheckboxColumn && cellIndex == RowSelectionCellIndex)
            ? (rowIndex, cellIndex) : null;
        if (!preservePointerFill)
            _pointerFillCell = null;
    }

    private void MarkPointerFillCell(int rowIndex, int cellIndex)
    {
        _pointerFillCell = (rowIndex, cellIndex);
    }

    private bool IsPointerFillCell(int rowIndex, int cellIndex)
    {
        return _pointerFillCell.HasValue
            && _pointerFillCell.Value.RowIndex == rowIndex
            && _pointerFillCell.Value.CellIndex == cellIndex;
    }

    private async Task ActivateCheckboxCellAsync(TValue item, int rowIndex, int cellIndex, bool focusGridHost)
    {
        if (!await CommitBatchEdit())
            return;

        var resolvedRowIndex = ResolveRowIndex(item, rowIndex);
        SetActiveCell(resolvedRowIndex, cellIndex);
        RememberKeyboardNavigationSource(item, resolvedRowIndex, cellIndex);
        _lastSelectedCell = (resolvedRowIndex, cellIndex);

        var cell = (resolvedRowIndex, cellIndex);
        var preserveCellSelection = SingleCellColumnMassEditEnabled
            && SelectionSettingsRef?.Mode == SelectionMode.Cell
            && _selectedCells.Count > 1
            && _selectedCells.Contains(cell);
        if (!preserveCellSelection)
        {
            _selectedCells.Clear();
            if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
                _selectedCells.Add(cell);
        }

        if (EventsRef?.CellSelected.HasDelegate == true)
        {
            var field = VisibleColumns.ElementAtOrDefault(cellIndex)?.Field ?? string.Empty;
            var value = string.IsNullOrWhiteSpace(field) ? null : GetPropertyValue(item, field);
            await EventsRef.CellSelected.InvokeAsync(new CellSelectEventArgs<TValue>
            {
                Data = item,
                RowIndex = resolvedRowIndex,
                CellIndex = cellIndex,
                CurrentValue = value
            });
        }

        await TryAppendTrailingNewRowFromLastCellAsync(item, resolvedRowIndex, cellIndex, beginEdit: false);

        if (focusGridHost)
            await FocusGridHostAsync();

        await InvokeAsync(StateHasChanged);
    }

    private Task HandleCheckboxMouseDown(TValue item, int rowIndex, int cellIndex, MouseEventArgs args) =>
        HandleCellMouseDown(item, rowIndex, cellIndex, args);

    private async Task HandleCheckboxKeyDown(TValue item, int rowIndex, int cellIndex, GridColumn col, KeyboardEventArgs e)
    {
        var resolvedRowIndex = ResolveRowIndex(item, rowIndex);

        if (TryGetHorizontalKeyboardNavigation(e, out var backwards, out var allowRowWrap))
        {
            SetActiveCell(resolvedRowIndex, cellIndex);
            RememberKeyboardNavigationSource(item, resolvedRowIndex, cellIndex);
            _lastSelectedCell = (resolvedRowIndex, cellIndex);
            _selectedCells.Clear();
            if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
                _selectedCells.Add((resolvedRowIndex, cellIndex));

            await NavigateToAdjacentEditTargetAsync(item, resolvedRowIndex, cellIndex, backwards, allowRowWrap);
            return;
        }

        if (TryGetVerticalKeyboardNavigation(e, out var rowDelta))
        {
            SetActiveCell(resolvedRowIndex, cellIndex);
            RememberKeyboardNavigationSource(item, resolvedRowIndex, cellIndex);
            _lastSelectedCell = (resolvedRowIndex, cellIndex);
            _selectedCells.Clear();
            if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
                _selectedCells.Add((resolvedRowIndex, cellIndex));

            await NavigateToVerticalEditTargetAsync(item, resolvedRowIndex, cellIndex, rowDelta);
            return;
        }

        if (e.Key is " " or "Spacebar" or "Enter" or "NumpadEnter")
        {
            SetActiveCell(resolvedRowIndex, cellIndex);
            RememberKeyboardNavigationSource(item, resolvedRowIndex, cellIndex);
            _lastSelectedCell = (resolvedRowIndex, cellIndex);
            _selectedCells.Clear();
            if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
                _selectedCells.Add((resolvedRowIndex, cellIndex));

            await HandleCheckboxToggle(item, col);
        }
    }

    private int ResolveRowIndex(TValue item, int fallbackIndex)
    {
        if (TryResolveBlazorServerRowIndex(item, fallbackIndex, out var optimizedIndex))
            return optimizedIndex;

        if (UsesProviderGrouping)
        {
            var visibleRows = GetVisibleRowItems();
            var visibleIndex = visibleRows.FindIndex(candidate =>
                EqualityComparer<TValue>.Default.Equals(candidate, item));
            return visibleIndex >= 0 ? visibleIndex : fallbackIndex;
        }

        if (UsesItemsProvider)
        {
            for (var localIndex = 0; localIndex < _providerWindowItems.Count; localIndex++)
            {
                if (EqualityComparer<TValue>.Default.Equals(_providerWindowItems[localIndex], item))
                    return _providerWindowStart + localIndex;
            }

            return fallbackIndex;
        }

        if (DataSource is IList<TValue> list)
        {
            if (_renderPassActive && item is not null)
            {
                var lookup = GetRenderRowIndexLookup(list);
                if (lookup.TryGetValue(item, out var cachedIndex))
                    return cachedIndex;
            }

            GridServerOptimizationDiagnostics.BaselineIndexOfCalls++;
            var idx = list.IndexOf(item);
            if (idx >= 0)
                return idx;
        }

        if (DataSource != null)
        {
            var visibleRows = GetVisibleRowItems();
            var visibleIndex = visibleRows.FindIndex(candidate =>
                EqualityComparer<TValue>.Default.Equals(candidate, item));
            if (visibleIndex >= 0)
                return visibleIndex;
        }

        return fallbackIndex;
    }

    private Dictionary<object, int> GetRenderRowIndexLookup(IList<TValue> list)
    {
        if (ReferenceEquals(_renderRowIndexLookupSource, list) && _renderRowIndexLookup != null)
            return _renderRowIndexLookup;

        GridServerOptimizationDiagnostics.BaselineRenderLookupBuilds++;
        GridServerOptimizationDiagnostics.BaselineRenderLookupRows += list.Count;
        var lookup = new Dictionary<object, int>(Math.Max(0, list.Count));
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not { } item)
                continue;

            lookup.TryAdd(item, i);
        }

        _renderRowIndexLookupSource = list;
        _renderRowIndexLookup = lookup;
        return lookup;
    }

    private TValue? GetItemAtResolvedRowIndex(int rowIndex)
    {
        if (rowIndex < 0)
            return default;

        if (UsesItemsProvider)
        {
            if (UsesProviderGrouping)
            {
                var loadedRows = GetVisibleRowItems();
                return rowIndex < loadedRows.Count ? loadedRows[rowIndex] : default;
            }

            var localIndex = rowIndex - _providerWindowStart;
            return localIndex >= 0 && localIndex < _providerWindowItems.Count
                ? _providerWindowItems[localIndex]
                : default;
        }

        if (DataSource is IList<TValue> list && rowIndex < list.Count)
            return list[rowIndex];

        var visible = GetVisibleRowItems();
        return rowIndex < visible.Count ? visible[rowIndex] : default;
    }

    /// <summary>
    /// Flat list of currently-visible data items in display order.
    /// When grouping is off this is just <see cref="PagedData"/>; when
    /// grouping is on it walks the group tree and skips items inside
    /// collapsed groups. Drives drag-select and Shift-range so the
    /// "selected count" matches what the user actually visually selected,
    /// rather than the underlying <c>DataSource</c> index span (which can
    /// include hundreds of rows hidden in collapsed groups or in other
    /// groups whose items happen to fall between the anchor and current
    /// rows in <c>DataSource</c> order).
    /// </summary>
    private List<TValue> GetVisibleRowItems()
    {
        if (_groupDescriptors.Count == 0)
            return GetBlazorServerNavigationRows() ?? PagedData.ToList();

        var result = new List<TValue>();
        void Walk(IEnumerable<GroupResult<TValue>> groups)
        {
            foreach (var g in groups)
            {
                if (g.IsCollapsed) continue;
                var subList = g.SubGroups as ICollection<GroupResult<TValue>> ?? g.SubGroups?.ToList();
                if (subList != null && subList.Count > 0)
                    Walk(subList);
                else if (g.Items != null)
                    result.AddRange(g.Items);
            }
        }
        Walk(UsesProviderGrouping ? _providerRootGroups : GroupedData);
        return result;
    }

    private List<TValue> GetKeyboardNavigationRowItems()
    {
        var optimizedRows = GetBlazorServerNavigationRows();
        if (optimizedRows != null)
            return optimizedRows;

        var rows = _groupDescriptors.Count == 0
            ? SortedData.ToList()
            : GetVisibleRowItems();
        GridServerOptimizationDiagnostics.BaselineNavigationRowBuilds++;
        GridServerOptimizationDiagnostics.BaselineNavigationRowsMaterialized += rows.Count;
        return rows;
    }

    private async Task ToggleRowSelection(TValue item, int rowIndex, GridSelectionChangeSource source = GridSelectionChangeSource.Pointer)
    {
        _focusedGroupPath = null;

        if (EventsRef?.RowSelecting.HasDelegate == true)
        {
            var args = new RowSelectEventArgs<TValue> { Data = item, RowIndex = rowIndex };
            await EventsRef.RowSelecting.InvokeAsync(args);
            if (args.Cancel) return;
        }

        if (!_selectedItems.Remove(item))
        {
            if ((SelectionSettingsRef?.Type ?? SelectionType.Single) == SelectionType.Single)
                _selectedItems.Clear();
            _selectedItems.Add(item);
        }

        _lastSelectedItem = item;
        _lastSelectedRowIndex = ResolveRowIndex(item, rowIndex);

        if (EventsRef?.RowSelected.HasDelegate == true)
            await EventsRef.RowSelected.InvokeAsync(new RowSelectEventArgs<TValue> { Data = item, RowIndex = rowIndex });

        await NotifySelectionChangedAsync(source);
    }

    private void ToggleSelectAll(ChangeEventArgs e)
    {
        ToggleSelectAll();
    }

    private void ToggleSelectAll(bool _)
    {
        ToggleSelectAll();
    }

    private void ToggleSelectAll()
    {
        if (AllRowsSelected)
            _selectedItems.Clear();
        else
            foreach (var item in UsesProviderGrouping ? GetVisibleRowItems() : PagedData)
                _selectedItems.Add(item);
        _ = NotifySelectionChangedAsync(GridSelectionChangeSource.Programmatic);
    }

    // ── Editing ──────────────────────────────────────────────────────────

    private async Task StartEdit(TValue item, int rowIndex)
    {
        if (EventsRef?.OnBeginEdit.HasDelegate == true)
        {
            var args = new RowEditEventArgs<TValue> { Data = item, RowIndex = rowIndex };
            await EventsRef.OnBeginEdit.InvokeAsync(args);
            if (args.Cancel) return;
        }

        _editItem = CloneItem(item);
        _editingRowIndex = rowIndex;
        _isEditing = true;
        InitializeRowValidationContext();
    }

    private void StartAdd()
    {
        _editItem = CreateNewItem();
        _editingRowIndex = -1;
        _isEditing = true;
        InitializeRowValidationContext();
    }

    private async Task SaveEdit()
    {
        if (_editItem == null) return;

        if (!ValidateRowEdit())
        {
            await InvokeAsync(StateHasChanged);
            return;
        }

        if (_editingRowIndex >= 0)
        {
            // Update existing
            if (EventsRef?.RowUpdating.HasDelegate == true)
            {
                var args = new RowEditEventArgs<TValue> { Data = _editItem, RowIndex = _editingRowIndex };
                await EventsRef.RowUpdating.InvokeAsync(args);
                if (args.Cancel) return;
            }

            var list = DataSource as IList<TValue>;
            if (list != null)
            {
                var pagedList = SortedData.ToList();
                var actualIdx = IsPagingActive
                    ? (_pageState.CurrentPage - 1) * _pageState.PageSize + _editingRowIndex
                    : _editingRowIndex;

                if (actualIdx >= 0 && actualIdx < pagedList.Count)
                {
                    var original = pagedList[actualIdx];
                    var origIdx = list.IndexOf(original);
                    if (origIdx >= 0)
                        CopyProperties(_editItem, list[origIdx]!);
                }
            }

            LogGridAction("RowUpdated", $"Row {_editingRowIndex}");
            if (EventsRef?.RowUpdated.HasDelegate == true)
                await EventsRef.RowUpdated.InvokeAsync(new RowEditEventArgs<TValue> { Data = _editItem, RowIndex = _editingRowIndex });
        }
        else
        {
            // Add new
            if (EventsRef?.RowCreating.HasDelegate == true)
            {
                var args = new RowEditEventArgs<TValue> { Data = _editItem };
                await EventsRef.RowCreating.InvokeAsync(args);
                if (args.Cancel) return;
            }

            var list = DataSource as IList<TValue>;
            if (list != null)
            {
                if (EditSettingsRef?.NewRowPosition == NewRowPosition.Top)
                    list.Insert(0, _editItem);
                else
                    list.Add(_editItem);
            }

            LogGridAction("RowCreated", "New row");
            if (EventsRef?.RowCreated.HasDelegate == true)
                await EventsRef.RowCreated.InvokeAsync(new RowEditEventArgs<TValue> { Data = _editItem });
        }

        ClearPassViewMemos();
        InvalidateBlazorServerOptimizationCaches();
        _isEditing = false;
        DisposeRowValidationContext();
        _editItem = default;
        _editingRowIndex = -1;
    }

    private void CancelEdit()
    {
        _isEditing = false;
        DisposeRowValidationContext();
        _editItem = default;
        _editingRowIndex = -1;
    }

    private Task DeleteRow(TValue item, int rowIndex) => RequestRowDeletionAsync([(item, rowIndex)]);

    private async Task HandleCommand(string type, TValue item, int rowIndex)
    {
        switch (type.ToLower())
        {
            case "edit":
                await StartEdit(item, rowIndex);
                break;
            case "delete":
                await DeleteRow(item, rowIndex);
                break;
            case "save":
                await SaveEdit();
                break;
            case "cancel":
                CancelEdit();
                break;
        }
    }

    // ── Batch Cell Editing ─────────────────────────────────────────────

    private async Task StartBatchEdit(TValue item, int rowIndex, GridColumn col, double? clientX = null, bool replaceOnFirstInput = false, bool openDropdownOnRender = false, bool selectAllOnStart = false)
    {
        await TryStartBatchEdit(item, rowIndex, col, clientX, replaceOnFirstInput, openDropdownOnRender, selectAllOnStart);
    }

    private async Task<bool> TryStartBatchEdit(TValue item, int rowIndex, GridColumn col, double? clientX = null, bool replaceOnFirstInput = false, bool openDropdownOnRender = false, bool selectAllOnStart = false)
    {
        if (!col.AllowEditing || string.IsNullOrEmpty(col.Field) || col.IsPrimaryKey) return false;
        if (EditSettingsRef?.AllowEditing != true || EditSettingsRef.Mode != EditMode.Batch) return false;
        if (!IsCellEditableForItem(item, col)) return false;

        // Re-entrancy guard: if this exact cell is ALREADY being batch-edited,
        // keep the live editor instead of commit-and-restart. Dropdown cells
        // can still be upgraded from "closed editor visible" to "open list"
        // when a later click asks for OpenOnRender.
        if (IsBatchEditing(item, col.Field))
        {
            if (openDropdownOnRender && HasEditOptions(col, item) && !_batchDropdownOpenOnRender)
            {
                _batchDropdownOpenOnRender = true;
                await InvokeAsync(StateHasChanged);
            }

            return true;
        }

        // Save previous edit if any. When another batch editor is about to
        // open, defer trailing-row maintenance until the new target is anchored;
        // otherwise an inline-new-row promotion can insert the blank template
        // row under the user's pointer before the click finishes.
        if (!await CommitBatchEdit(deferTrailingNewRowEnsure: true))
            return false;

        if (col.Type == ColumnType.CheckBox)
        {
            await FlushDeferredTrailingNewRowEnsureAsync();
            await HandleCheckboxToggle(item, col);
            return false;
        }

        if (EventsRef?.OnCellEdit.HasDelegate == true)
        {
            var args = new CellEditArgs<TValue> { Data = item, ColumnName = col.Field };
            await EventsRef.OnCellEdit.InvokeAsync(args);
            // Per-row / per-column edit veto (VB6 gData_BeforeEdit parity).
            if (args.Cancel)
            {
                await FlushDeferredTrailingNewRowEnsureAsync();
                return false;
            }
        }

        ClearBatchDropdownTypeSelectBuffer();
        _batchEditItem = item;
        _batchEditRowIndex = ResolveRowIndex(item, rowIndex);
        _batchEditField = col.Field;
        _batchEditValue = col.Type == ColumnType.Number && ShowsBlankTrailingNewRow(item)
            ? ""
            : GetPropertyValue(item, col.Field)?.ToString() ?? "";
        _batchEditDirty = false;  // Reset on every new edit start.
        _clientBufferedTypingUnattached = false;
        _batchEditReplaceOnFirstInput = replaceOnFirstInput;
        _batchDropdownOpenOnRender = openDropdownOnRender && HasEditOptions(col, item);
        _batchEditInputRef = default;
        // Focus every batch input after render so single-click editing is
        // immediately typeable.
        // Owner editor spec 2026-07-24:
        //   • SINGLE-click edit start (selectAllOnStart=true from the mouse
        //     click sites) opens with the WHOLE text selected, so typing
        //     replaces it — same feel as multi-select mass edit.
        //   • DOUBLE-click start (HandleCellDblClick passes clientX only)
        //     places the caret at the clicked character instead.
        //   • A later double-click inside the open editor is native browser
        //     behavior (selects the text) and is not touched here.
        // New edit session → new @key on the uncontrolled editor so it re-captures
        // this cell's starting value (the value attribute is otherwise frozen for
        // the life of the component instance).
        _batchEditGeneration++;
        _batchEditStartedUtc = DateTime.UtcNow;
        _pendingBatchEditFocus = true;
        _pendingBatchEditSelectAll = selectAllOnStart || (col.SelectAllOnEdit && clientX == null);
        _pendingBatchEditClientX = _pendingBatchEditSelectAll ? null : clientX;
        _batchEditHostKeyHandoffOpen = !HasEditOptions(col, item) && col.Type != ColumnType.CheckBox;
        return true;
    }

    // When the batch edit started (UTC). Used by HandleCellDblClick to tell the
    // tail of the OPENING double-click gesture (re-place the caret at the click)
    // apart from a later double-click on a long-open editor (leave the native
    // select-the-text behavior alone). Owner editor spec 2026-07-24.
    private DateTime _batchEditStartedUtc;
    private const int BatchEditOpeningGestureMs = 600;

    // Bumped once per edit session; used as the @key on the uncontrolled batch
    // editor so each new edit gets a fresh component that re-captures its value.
    private int _batchEditGeneration;

    private bool CanToggleCheckboxColumn(GridColumn col)
    {
        return col.Type == ColumnType.CheckBox
            && col.AllowEditing
            && !col.IsPrimaryKey
            && !string.IsNullOrWhiteSpace(col.Field)
            && EditSettingsRef?.AllowEditing == true;
    }

    private Task HandleCheckboxToggle(TValue item, GridColumn col, bool newValue)
    {
        return HandleCheckboxToggle(item, col, new ChangeEventArgs { Value = newValue });
    }

    private async Task HandleCheckboxToggle(TValue item, GridColumn col, ChangeEventArgs? e = null)
    {
        if (!CanToggleCheckboxColumn(col))
            return;
        if (!IsCellEditableForItem(item, col))
        {
            // The native input may have toggled client-side before this veto —
            // re-render so the DOM snaps back to the model value.
            await InvokeAsync(StateHasChanged);
            return;
        }

        if (!await CommitBatchEdit())
            return;

        var newValue = e?.Value is bool changedValue
            ? changedValue
            : !GetBoolValue(item, col.Field);

        var targets = ResolveCheckboxToggleTargets(item, col);
        targets.RemoveAll(t => !IsCellEditableForItem(t, col));
        var changedAny = false;
        foreach (var target in targets)
        {
            if (EventsRef?.OnCellEdit.HasDelegate == true)
            {
                var editArgs = new CellEditArgs<TValue> { Data = target, ColumnName = col.Field };
                await EventsRef.OnCellEdit.InvokeAsync(editArgs);
                if (editArgs.Cancel)
                    continue;
            }

            if (!SetPropertyObjectValue(target, col.Field, newValue))
                continue;

            changedAny = true;

            if (EventsRef?.OnCellSave.HasDelegate == true)
            {
                await EventsRef.OnCellSave.InvokeAsync(new CellSaveArgs<TValue>
                {
                    Data = target,
                    ColumnName = col.Field,
                    Value = newValue
                });
            }
        }

        if (!changedAny)
        {
            await InvokeAsync(StateHasChanged);
            return;
        }

        LogGridCellSave(col.Field, newValue, targets.Count);
        if (targets.Count > 1)
        {
            RecordGridMultiSelectEditGraph(
                editMode: "CheckboxMassToggle",
                field: col.Field,
                newValue: newValue,
                selectedRowCount: _selectedItems.Count,
                selectedCellCount: _selectedCells.Count,
                targetRowCount: targets.Count,
                updatedCellCount: targets.Count);
        }

        await EnsureTrailingNewRowIfNeededAsync();

        var rowIndex = ResolveRowIndex(item, -1);
        var cellIndex = ResolveVisibleColumnIndex(col.Field);
        if (rowIndex >= 0 && cellIndex >= 0)
            await TryAppendTrailingNewRowFromLastCellAsync(item, rowIndex, cellIndex, beginEdit: false);

        await InvokeAsync(StateHasChanged);
    }

    private List<TValue> ResolveCheckboxToggleTargets(TValue primary, GridColumn col)
    {
        // SingleCell column mass-edit (cell-selection) fan-out.
        if (SingleCellColumnMassEditEnabled)
        {
            var cellTargets = ResolveSingleCellColumnMassEditTargets(primary, col);
            return cellTargets.Count > 1 && cellTargets.Contains(primary)
                ? cellTargets
                : new List<TValue> { primary };
        }

        // Multi-ROW selection fan-out — mirrors the type-ahead / batch-edit bulk
        // edit (see CommitBatchEdit): when several rows are selected and the
        // toggled row is one of them, apply the new checkbox value to every
        // selected row so a CheckBox column participates in multi-edit like the
        // text / number / option columns already do. Reached only from the
        // keyboard toggle (Space/Enter) and FullMultiSelect click-toggles, where
        // the multi-selection survives the gesture; a plain VBMultiSelect click
        // has already collapsed the selection, so this naturally no-ops there.
        if (SelectionSettingsRef?.Mode != SelectionMode.Cell
            && _selectedItems.Count > 1
            && _selectedItems.Contains(primary))
        {
            var rowTargets = new List<TValue> { primary };
            if (DataSource != null)
            {
                foreach (var d in DataSource)
                {
                    if (!EqualityComparer<TValue>.Default.Equals(d, primary)
                        && _selectedItems.Contains(d))
                    {
                        rowTargets.Add(d);
                    }
                }
            }

            if (rowTargets.Count > 1)
                return rowTargets;
        }

        return new List<TValue> { primary };
    }

    private async Task HandleEditButtonClick(TValue item, GridColumn col)
    {
        if (string.IsNullOrWhiteSpace(col.Field))
            return;

        if (EventsRef?.OnEditButtonClick.HasDelegate != true)
            return;

        // The … button is visible WHILE this cell's editor is open (VB6
        // ComboList "|..." parity). The editor closes before the host's picker
        // or text dialog opens, so neither races a blur-commit or a
        // required-list rejection underneath it.
        if (IsBatchEditing(item, col.Field))
            await EndBatchEditForEditButtonAsync();

        await EventsRef.OnEditButtonClick.InvokeAsync(new CellEditButtonArgs<TValue>
        {
            Data = item,
            ColumnName = col.Field,
            Column = col
        });
    }

    // A typed entry the column accepts is committed, so the host opens on it (a
    // cancelled pick keeps it). One its required list refuses is discarded, so the
    // picker's result replaces it; that check runs here rather than in
    // CommitBatchEdit, whose rejection shows the not-found message and reselects
    // the editor first. An editor that was opened but not typed in just closes:
    // committing it would copy its value across a multi-row selection. A combo
    // editor holds its typed text inside the dropdown until it blurs, so it is
    // left to that blur.
    private async Task EndBatchEditForEditButtonAsync()
    {
        if (_batchDropdownEditorRef != null)
            return;

        var entryBefore = _batchEditValue;
        var typed = _batchEditDirty;
        await SynchronizeClientBufferedBatchEditorValueAsync();
        typed |= !string.Equals(_batchEditValue, entryBefore, StringComparison.Ordinal);

        if (typed && !IsBatchEditEntryRefusedByList() && await CommitBatchEdit())
        {
            await FocusGridHostAsync();
            return;
        }

        await CancelActiveBatchEditAsync();
    }

    private bool IsBatchEditEntryRefusedByList()
    {
        var column = ResolveBatchEditColumn(_batchEditField);
        var entry = ApplyColumnMaxLength(_batchEditValue ?? "", column);
        return !TryResolveRequiredEditValue(column, _batchEditItem, entry, out _, out _);
    }

    // A double-click on an edit button raises OnEditButtonClick once: the click that
    // completes it (MouseEventArgs.Detail >= 2) on the button whose first click was just
    // handled is dropped. A double-click whose first press landed on the cell (before the
    // button was painted) still opens from its second click.
    private const int EditButtonDoubleClickWindowMs = 800;
    private TValue? _lastEditButtonClickItem;
    private string? _lastEditButtonClickField;
    private long _lastEditButtonClickTicks;

    private Task HandleEditButtonPointerClick(TValue item, GridColumn col, MouseEventArgs args)
    {
        var now = Environment.TickCount64;
        var completesDoubleClick = args.Detail >= 2
            && _lastEditButtonClickField != null
            && now - _lastEditButtonClickTicks <= EditButtonDoubleClickWindowMs
            && string.Equals(_lastEditButtonClickField, col.Field, StringComparison.Ordinal)
            && EqualityComparer<TValue>.Default.Equals(_lastEditButtonClickItem!, item);

        _lastEditButtonClickItem = item;
        _lastEditButtonClickField = col.Field;
        _lastEditButtonClickTicks = now;

        return completesDoubleClick ? Task.CompletedTask : HandleEditButtonClick(item, col);
    }

    private async Task<bool> TryInvokeActiveEditButtonAsync(KeyboardEventArgs e)
    {
        if (e.Key is not ("Enter" or "NumpadEnter"))
            return false;
        if (e.AltKey || e.CtrlKey || e.MetaKey)
            return false;
        if (_batchEditItem != null || !_activeCell.HasValue)
            return false;

        var column = VisibleColumns.ElementAtOrDefault(_activeCell.Value.CellIndex);
        if (column == null
            || !column.ShowEditButton
            || string.IsNullOrWhiteSpace(column.Field)
            || EventsRef?.OnEditButtonClick.HasDelegate != true)
        {
            return false;
        }

        var item = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
        if (item == null || !ShouldShowEditButtonForItem(column, item))
            return false;

        RememberKeyboardNavigationSource(item, _activeCell.Value.RowIndex, _activeCell.Value.CellIndex);
        await HandleEditButtonClick(item, column);
        return true;
    }

    /// <summary>
    /// Enter opens the popup a host cell template renders for itself. The
    /// template's click handler is not reachable from C#, so activation is a
    /// DOM click; the column must declare a Field, which is also what makes the
    /// cell keyboard-reachable in the first place.
    /// </summary>
    private async Task<bool> TryActivateActiveCellTemplatePopupAsync(KeyboardEventArgs e)
    {
        if (e.Key is not ("Enter" or "NumpadEnter"))
            return false;
        if (e.AltKey || e.CtrlKey || e.MetaKey || e.ShiftKey)
            return false;
        if (_batchEditItem != null || _isEditing || !_activeCell.HasValue)
            return false;

        var column = VisibleColumns.ElementAtOrDefault(_activeCell.Value.CellIndex);
        if (column?.EffectiveTemplate == null || string.IsNullOrWhiteSpace(column.Field))
            return false;

        var item = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
        if (item == null)
            return false;

        // Absolute row index in the SAME list the row loop stamps as data-ari
        // — the identity the client resolves the cell by. Grouped rows carry
        // no data-ari, so they pass -1.
        var renderRows = GetBlazorServerRenderRows() ?? (PagedData as IList<TValue> ?? PagedData.ToList());
        var ari = _groupDescriptors.Count > 0 ? -1 : renderRows.IndexOf(item);

        _suppressNextCellClickFromKeyActivation = true;
        _suppressNextCellClickFromKeyActivationUntilUtc = DateTime.UtcNow.AddMilliseconds(750);

        bool activated;
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            activated = await _gridJsModule.InvokeAsync<bool>(
                "activateActiveCellPopup", _gridHostElement, ari, column.Field);
        }
        catch
        {
            // Prerender / circuit teardown: fall through to the rest of the chain.
            _suppressNextCellClickFromKeyActivation = false;
            return false;
        }

        if (!activated)
        {
            _suppressNextCellClickFromKeyActivation = false;
            return false;
        }

        RememberKeyboardNavigationSource(item, _activeCell.Value.RowIndex, _activeCell.Value.CellIndex);
        return true;
    }

    private bool ConsumeKeyActivationClickSuppression()
    {
        if (!_suppressNextCellClickFromKeyActivation)
            return false;

        _suppressNextCellClickFromKeyActivation = false;
        return DateTime.UtcNow <= _suppressNextCellClickFromKeyActivationUntilUtc;
    }

    private async Task<bool> TryOpenActiveDropDownAsync(KeyboardEventArgs e)
    {
        if (e.Key is not ("Enter" or "NumpadEnter"))
            return false;
        if (e.AltKey || e.CtrlKey || e.MetaKey || e.ShiftKey)
            return false;
        if (_isEditing)
            return false;

        // A CLOSED dropdown editor already mounted on the active cell (the
        // two-click convention's first-click state): Enter upgrades it to the
        // open list, exactly like the second click (owner rule — Enter on a
        // dropdown cell opens the dropdown). An OPEN list never reaches here:
        // the host relay in TryApplyKeyToActiveBatchDropdownAsync commits
        // Enter first.
        if (_batchEditItem != null)
        {
            if (string.IsNullOrWhiteSpace(_batchEditField) || _batchDropdownOpenOnRender)
                return false;

            var editCol = ResolveBatchEditColumn(_batchEditField);
            if (editCol == null || !HasEditOptions(editCol, _batchEditItem))
                return false;

            _batchDropdownOpenOnRender = true;
            await InvokeAsync(StateHasChanged);
            return true;
        }

        if (!_activeCell.HasValue)
            return false;
        if (!TryGetActiveKeyboardBatchEditCell(out var item, out var rowIndex, out var column))
            return false;
        if (!HasEditOptions(column, item))
            return false;

        RememberKeyboardNavigationSource(item, rowIndex, _activeCell.Value.CellIndex);
        var started = await TryStartBatchEdit(item, rowIndex, column, openDropdownOnRender: true);
        if (!started || !IsActiveBatchEditSource(item, column.Field))
            return false;

        _pendingBatchEditScrollIntoView = true;
        SyncDataSourceChangeTrackers();
        await InvokeAsync(StateHasChanged);
        return true;
    }

    private bool ShouldShowAlwaysEditButton(GridColumn col, TValue item)
    {
        if (!col.ShowEditButton || !col.AlwaysShowEditButton || string.IsNullOrWhiteSpace(col.Field))
            return false;

        return ShouldShowEditButtonForItem(col, item);
    }

    private bool ShouldShowActiveDisplayEditButton(GridColumn col, TValue item, bool showActiveEditButton)
    {
        if (!showActiveEditButton
            || !col.ShowEditButton
            || col.AlwaysShowEditButton
            || string.IsNullOrWhiteSpace(col.Field)
            || EventsRef?.OnEditButtonClick.HasDelegate != true)
        {
            return false;
        }

        return ShouldShowEditButtonForItem(col, item);
    }

    private bool ShouldShowEditButtonForItem(GridColumn col, TValue item)
    {
        if (col.ShowEditButtonPredicate == null)
            return true;

        try
        {
            return col.ShowEditButtonPredicate.Invoke(item!);
        }
        catch
        {
            return false;
        }
    }

    private void RenderDisplayCellContent(RenderTreeBuilder builder, int sequence, TValue item, GridColumn col, bool showActiveEditButton = false, EventCallback<MouseEventArgs>? cachedActionClick = null)
    {
        var text = GetBlazorServerRenderDisplayValue(item, col);
        var renderedText = string.IsNullOrEmpty(text) ? "\u00a0" : text;

        if (TryGetTypeSearchHighlight(text, item, col, out var matchedText, out var remainingText))
        {
            builder.OpenElement(sequence, "span");
            builder.AddAttribute(sequence + 1, "class", "fx-type-search-match");
            builder.AddContent(sequence + 2, matchedText);
            builder.CloseElement();
            builder.AddContent(sequence + 3, remainingText);
            return;
        }

        if (!ShouldShowAlwaysEditButton(col, item) && !ShouldShowActiveDisplayEditButton(col, item, showActiveEditButton))
        {
            builder.AddContent(sequence, renderedText);
            return;
        }

        var buttonItem = item;
        var buttonCol = col;
        var editButtonText = string.IsNullOrWhiteSpace(col.EditButtonText) ? "..." : col.EditButtonText;
        if (editButtonText == "...")
        {
            builder.OpenElement(sequence, "span");
            builder.AddAttribute(sequence + 1, "class", "fx-cell-action-content");

            builder.OpenElement(sequence + 2, "span");
            builder.AddAttribute(sequence + 3, "class", "fx-cell-action-text");
            builder.AddContent(sequence + 4, renderedText);
            builder.CloseElement();

            builder.OpenElement(sequence + 5, "button");
            builder.AddAttribute(sequence + 6, "type", "button");
            builder.AddAttribute(sequence + 7, "class", "fx-cell-action-btn fx-cell-action-ellipsis-btn");
            builder.AddAttribute(sequence + 8, "onclick", cachedActionClick
                ?? EventCallback.Factory.Create<MouseEventArgs>(this, e => HandleEditButtonPointerClick(buttonItem, buttonCol, e)));
            builder.AddEventStopPropagationAttribute(sequence + 9, "onclick", true);
            builder.AddAttribute(sequence + 10, "onmousedown", EventCallback.Factory.Create<MouseEventArgs>(this, _ => { }));
            builder.AddEventStopPropagationAttribute(sequence + 11, "onmousedown", true);
            builder.AddEventPreventDefaultAttribute(sequence + 12, "onmousedown", true);
            // The button's click already opened its window: the double-click it completes
            // must not reach the cell's or row's double-click handlers as well.
            builder.AddEventStopPropagationAttribute(sequence + 13, "ondblclick", true);
            builder.AddContent(sequence + 14, "...");
            builder.CloseElement();

            builder.CloseElement();
            return;
        }

        builder.OpenElement(sequence, "button");
        builder.AddAttribute(sequence + 1, "type", "button");
        builder.AddAttribute(sequence + 2, "class", "fx-cell-action-btn fx-cell-action-command");
        builder.AddAttribute(sequence + 3, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, e => HandleEditButtonPointerClick(buttonItem, buttonCol, e)));
        builder.AddEventStopPropagationAttribute(sequence + 4, "onclick", true);
        builder.AddAttribute(sequence + 5, "onmousedown", EventCallback.Factory.Create<MouseEventArgs>(this, _ => { }));
        builder.AddEventStopPropagationAttribute(sequence + 6, "onmousedown", true);
        builder.AddEventPreventDefaultAttribute(sequence + 7, "onmousedown", true);
        builder.AddEventStopPropagationAttribute(sequence + 8, "ondblclick", true);
        builder.AddContent(sequence + 9, editButtonText);
        builder.CloseElement();
    }

    private bool TryGetTypeSearchHighlight(
        string text,
        TValue item,
        GridColumn col,
        out string matchedText,
        out string remainingText)
    {
        matchedText = "";
        remainingText = text;

        if (!EnableTypeSearch
            || !_hasTypeSearchMatch
            || _typeSearchBuffer.Length == 0
            || string.IsNullOrWhiteSpace(col.Field)
            || string.IsNullOrWhiteSpace(_typeSearchMatchField)
            || !string.Equals(col.Field, _typeSearchMatchField, StringComparison.OrdinalIgnoreCase)
            || _typeSearchMatchItem == null
            || !EqualityComparer<TValue>.Default.Equals(item, _typeSearchMatchItem))
        {
            return false;
        }

        if (!text.StartsWith(_typeSearchBuffer, StringComparison.CurrentCultureIgnoreCase))
            return false;

        var matchLength = Math.Min(_typeSearchBuffer.Length, text.Length);
        matchedText = text[..matchLength];
        remainingText = text[matchLength..];
        return true;
    }

    private bool TryGetCheckboxDisplayValue(TValue item, string field, out bool value)
    {
        var raw = GetPropertyValue(item, field);
        switch (raw)
        {
            case bool b:
                value = b;
                return true;
            case byte b:
                value = b != 0;
                return true;
            case short s:
                value = s != 0;
                return true;
            case int i:
                value = i != 0;
                return true;
            case long l:
                value = l != 0;
                return true;
            case decimal d:
                value = d != 0;
                return true;
            case double d:
                value = Math.Abs(d) > double.Epsilon;
                return true;
            case float f:
                value = Math.Abs(f) > float.Epsilon;
                return true;
            case string s when bool.TryParse(s, out var parsedBool):
                value = parsedBool;
                return true;
            case string s when int.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedInt):
                value = parsedInt != 0;
                return true;
            default:
                value = false;
                return false;
        }
    }

    private sealed record GridEditOption(string Value, string Text);

    private IEnumerable<string> GetRawEditOptions(GridColumn col, object? item)
    {
        if (col.EditOptionsProvider != null && item != null)
        {
            IEnumerable<string>? options = null;
            try
            {
                options = col.EditOptionsProvider(item);
            }
            catch
            {
                options = null;
            }

            if (options != null)
            {
                foreach (var option in options)
                    yield return option;
                yield break;
            }
        }

        if (col.EditOptions == null)
            yield break;

        foreach (var option in col.EditOptions)
            yield return option;
    }

    private IEnumerable<string> GetRawEditValueList(GridColumn col, object? item)
    {
        if (col.EditValueListProvider != null && item != null)
        {
            IEnumerable<string>? values = null;
            try { values = col.EditValueListProvider(item); } catch { values = null; }
            if (values != null)
            {
                foreach (var value in values)
                    yield return value;
                yield break;
            }
        }

        if (col.EditValueList != null)
        {
            foreach (var value in col.EditValueList)
                yield return value;
            yield break;
        }

        foreach (var option in GetRawEditOptions(col, item))
            yield return option;
    }

    private bool TryResolveRequiredEditValue(
        GridColumn? col,
        object? item,
        string candidate,
        out string resolvedValue,
        out string? validationMessage)
    {
        resolvedValue = candidate;
        validationMessage = null;
        if (col?.RequireEditValueInList != true)
            return true;

        var trimmedCandidate = candidate.Trim();

        // An EMPTY entry is always valid (VB6 MMain.ValidateField: EditText=""
        // short-circuits to True and blanks the cell) — clearing a value must
        // never be blocked by the membership check.
        if (trimmedCandidate.Length == 0)
        {
            resolvedValue = "";
            return true;
        }

        foreach (var rawValue in GetRawEditValueList(col, item))
        {
            var option = ParseEditOption(rawValue);
            if (string.Equals(option.Value.Trim(), trimmedCandidate, StringComparison.OrdinalIgnoreCase)
                || string.Equals(option.Text.Trim(), trimmedCandidate, StringComparison.OrdinalIgnoreCase))
            {
                resolvedValue = option.Value;
                return true;
            }
        }

        var columnName = string.IsNullOrWhiteSpace(col.HeaderText) ? col.Field : col.HeaderText;
        if (string.IsNullOrWhiteSpace(col.EditValueNotFoundMessage))
            validationMessage = $"{columnName} '{trimmedCandidate}' not found.";
        else if (col.EditValueNotFoundMessage.Contains("{0}", StringComparison.Ordinal))
            validationMessage = string.Format(CultureInfo.CurrentCulture, col.EditValueNotFoundMessage, trimmedCandidate);
        else
            validationMessage = col.EditValueNotFoundMessage;
        return false;
    }

    private bool HasEditOptions(GridColumn? col, object? item)
    {
        return col != null
            && (col.AllowCustomEditOptionValue || GetRawEditOptions(col, item).Any());
    }

    private IEnumerable<GridEditOption> GetEditOptions(GridColumn col, object? item)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in GetRawEditOptions(col, item))
        {
            var parsed = ParseEditOption(option);
            if (seen.Add(parsed.Value))
                yield return parsed;
        }
    }

    private static GridEditOption ParseEditOption(string? option)
    {
        var raw = option ?? string.Empty;
        return TryParseMappedEditOption(raw, out var value, out var text)
            ? new GridEditOption(value, text)
            : new GridEditOption(raw, raw);
    }

    private static bool TryParseMappedEditOption(string option, out string value, out string text)
    {
        value = option;
        text = option;

        if (string.IsNullOrEmpty(option) || option[0] != '#')
            return false;

        var separator = option.IndexOf(';');
        if (separator <= 1)
            return false;

        value = option[1..separator];
        text = option[(separator + 1)..];
        return true;
    }

    private bool TryGetEditOptionDisplayValue(GridColumn col, object? item, object? value, out string text)
    {
        text = string.Empty;

        var raw = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        foreach (var option in GetRawEditOptions(col, item))
        {
            var parsed = ParseEditOption(option);
            if (string.Equals(parsed.Value, raw, StringComparison.OrdinalIgnoreCase)
                || string.Equals(parsed.Text, raw, StringComparison.OrdinalIgnoreCase))
            {
                text = parsed.Text;
                return true;
            }
        }

        return false;
    }

    private async Task<bool> TryApplyKeyToActiveBatchDropdownAsync(KeyboardEventArgs e)
    {
        if (_batchEditItem == null || string.IsNullOrWhiteSpace(_batchEditField))
            return false;

        // While the dropdown's list is OPEN, the dropdown owns the keyboard
        // (owner rule): arrows/Home/End move its highlighted option, Enter
        // commits it, Escape closes without changing the value. An
        // Enter-opened list leaves DOM focus on the grid host, so these keys
        // land here — without the relay they fell through to cell navigation,
        // which committed the open editor and moved the active cell. A CLOSED
        // dropdown editor keeps grid semantics (arrows navigate away).
        var dropdown = _batchDropdownEditorRef;
        if (dropdown != null && await dropdown.TryHandleHostKeyDownAsync(e))
            return true;

        if (!IsDropdownTypeSelectKey(e))
            return false;

        var col = ResolveBatchEditColumn(_batchEditField);
        if (col == null || !HasEditOptions(col, _batchEditItem))
            return false;

        var options = GetEditOptions(col, _batchEditItem).ToList();
        if (options.Count == 0)
            return true;

        var now = DateTime.UtcNow;
        if (_batchDropdownTypeSelectBuffer.Length > 0
            && now - _batchDropdownTypeSelectLastInputUtc > DropdownTypeSelectResetDelay)
        {
            _batchDropdownTypeSelectBuffer = "";
        }

        _batchDropdownTypeSelectLastInputUtc = now;
        var requestedBuffer = _batchDropdownTypeSelectBuffer + e.Key;
        var repeatedCharacter = requestedBuffer.Length > 1
            && requestedBuffer.All(c => char.ToUpperInvariant(c) == char.ToUpperInvariant(requestedBuffer[0]));

        var matchIndex = FindEditOptionTypeSelectMatchIndex(options, requestedBuffer, cycleFromCurrent: repeatedCharacter);
        if (matchIndex < 0 && requestedBuffer.Length > 1)
        {
            requestedBuffer = e.Key;
            matchIndex = FindEditOptionTypeSelectMatchIndex(options, requestedBuffer, cycleFromCurrent: true);
        }

        _batchDropdownTypeSelectBuffer = requestedBuffer;
        if (matchIndex < 0)
            return true;

        UpdateBatchEditValue(_batchEditItem, _batchEditField, options[matchIndex].Value);
        if (await CommitBatchEdit())
            await FocusGridHostAsync();
        await InvokeAsync(StateHasChanged);
        return true;
    }

    private static bool IsDropdownTypeSelectKey(KeyboardEventArgs e)
    {
        return !e.AltKey
            && !e.CtrlKey
            && !e.MetaKey
            && e.Key is { Length: 1 }
            && !char.IsControl(e.Key[0])
            && !char.IsWhiteSpace(e.Key[0]);
    }

    private int FindEditOptionTypeSelectMatchIndex(IReadOnlyList<GridEditOption> options, string prefix, bool cycleFromCurrent)
    {
        if (options.Count == 0 || string.IsNullOrEmpty(prefix))
            return -1;

        var start = 0;
        if (cycleFromCurrent)
        {
            var currentIndex = options.ToList().FindIndex(option =>
                string.Equals(option.Value, _batchEditValue, StringComparison.OrdinalIgnoreCase)
                || string.Equals(option.Text, _batchEditValue, StringComparison.OrdinalIgnoreCase));
            start = currentIndex < 0 ? 0 : (currentIndex + 1) % options.Count;
        }

        for (var offset = 0; offset < options.Count; offset++)
        {
            var index = (start + offset) % options.Count;
            var option = options[index];
            if (option.Text.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase)
                || (!string.Equals(option.Value, option.Text, StringComparison.Ordinal)
                    && option.Value.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase)))
            {
                return index;
            }
        }

        return -1;
    }

    private void RenderBatchEditor(RenderTreeBuilder builder, int sequence, TValue item, int rowIndex, GridColumn col)
    {
        var editItem = item;
        var editField = col.Field;
        var options = GetEditOptions(col, item).ToList();
        if (options.Count > 0 || col.AllowCustomEditOptionValue)
        {
            _pendingBatchEditFocus = false;

            builder.OpenComponent<DropDownListControl<string, GridEditOption>>(sequence);
            builder.SetKey((editItem, editField, rowIndex));
            builder.AddAttribute(sequence + 1, "DataSource", options);
            builder.AddAttribute(sequence + 2, "Value", _batchEditValue ?? string.Empty);
            builder.AddAttribute(sequence + 3, "ValueChanged", EventCallback.Factory.Create<string>(this, async value =>
            {
                UpdateBatchEditValue(editItem, editField, value ?? string.Empty);
                if (await CommitBatchEdit(editItem, editField))
                    await FocusGridHostAsync();
            }));
            // +2px so the closed control covers the cell's right grid-line and
            // the arrow sits flush with the cell border (no ~2px gap). The
            // editing cell is overflow:visible and only one cell edits at a
            // time, so the small overhang is invisible. Paired with the
            // max-width:calc(100% + 2px) rule in GridControl.razor.css.
            builder.AddAttribute(sequence + 4, "Width", "calc(100% + 2px)");
            builder.AddAttribute(sequence + 5, "CssClass", "fx-batch-dropdown");
            builder.AddAttribute(sequence + 6, "OpenOnRender", _batchDropdownOpenOnRender);
            builder.AddAttribute(sequence + 7, "OpenOnArrowClickOnly", true);
            builder.AddAttribute(sequence + 8, "Closed", EventCallback.Factory.Create(this, async () =>
            {
                if (await CommitBatchEdit(editItem, editField))
                    await FocusGridHostAsync();
            }));
            builder.AddAttribute(sequence + 9, "OnKeyDown", EventCallback.Factory.Create<KeyboardEventArgs>(this, e => HandleBatchEditKeyDown(editItem, editField, e)));
            builder.AddAttribute(sequence + 10, "TextFieldName", nameof(GridEditOption.Text));
            builder.AddAttribute(sequence + 11, "ValueFieldName", nameof(GridEditOption.Value));
            // Owner standard two-click flow: the first click placed this editor
            // CLOSED; the NEXT click must open it whether it lands on the arrow or
            // the body. The host div swallows clicks before the cell underneath can
            // upgrade, so the control itself must honor body clicks when closed.
            builder.AddAttribute(sequence + 12, "OpenOnClickWhenClosed", true);
            // Popup sizes to the option text, not the cell: a wide column no longer
            // drags a wide panel with it, and a narrow one no longer truncates choices.
            builder.AddAttribute(sequence + 17, "PanelFitContentWidth", true);
            // A CLOSED option-list editor is only the focused-cell cue: it must
            // retain the grid's browse-mode Up/Down navigation just like VB6.
            // Once its list is open, DropDownListControl keeps the arrows itself.
            builder.AddAttribute(sequence + 18, "DelegateVerticalArrows", true);
            builder.AddAttribute(sequence + 13, "Editable", col.AllowCustomEditOptionValue);
            // A custom-value combo is a free-text input: without the column cap it
            // accepts an unbounded paste and the save dies on the DB length.
            if (col.MaxLength is > 0)
                builder.AddAttribute(sequence + 16, "MaxLength", col.MaxLength.Value);
            builder.AddAttribute(sequence + 14, "AutoFocus", col.AllowCustomEditOptionValue);
            builder.AddAttribute(sequence + 19, "TextChanged", EventCallback.Factory.Create<string>(this,
                text => UpdateBatchEditValue(editItem, editField, text)));
            // Staging every keystroke above makes the control's Value equal the typed text, so its
            // blur publish is a no-op and ValueChanged never fires. Without this the typed custom
            // value is staged but never written to the row.
            builder.AddAttribute(sequence + 20, "EditableCommitted", EventCallback.Factory.Create(this, async () =>
            {
                if (await CommitBatchEdit(editItem, editField))
                    await FocusGridHostAsync();
            }));
            builder.AddComponentReferenceCapture(sequence + 15, component =>
                _batchDropdownEditorRef = component as DropDownListControl<string, GridEditOption>);
            builder.CloseComponent();
        }
        else if (col.Type == ColumnType.Date)
        {
            // Focus flows through the captured input ref like the text
            // editor — clearing the pending-focus flag here left the editor
            // unfocused, so typed keys hit the grid host and vanished.
            _pendingBatchEditSelectAll = false;
            _pendingBatchEditClientX = null;

            builder.OpenComponent<DateTextControls<DateTime?>>(sequence);
            builder.SetKey((editItem, editField, rowIndex, _batchEditGeneration));
            builder.AddAttribute(sequence + 1, "Value", ParseBatchEditDateValue(_batchEditValue));
            builder.AddAttribute(sequence + 2, "ValueChanged", EventCallback.Factory.Create<DateTime?>(this, async value =>
            {
                UpdateBatchEditValue(editItem, editField, FormatBatchEditDateValue(value));
                if (await CommitBatchEdit(editItem, editField))
                    await FocusGridHostAsync();
            }));
            builder.AddAttribute(sequence + 3, "Format", string.IsNullOrWhiteSpace(col.Format) ? "MM/dd/yyyy" : col.Format);
            builder.AddAttribute(sequence + 4, "CssClass", "fx-batch-datepicker");
            builder.AddAttribute(sequence + 5, "Style", "width:100%;height:100%;display:block;");
            builder.AddAttribute(sequence + 6, "OpenCalendarOnDoubleClick", col.OpenDateCalendarOnDoubleClick);
            // Same uncontrolled contract as the text editor: the DOM owns the
            // typed text; every keystroke lands in _batchEditValue so a
            // click-away commit saves what was typed (VB6 gInsurance
            // ValidateEdit — free typing, format on commit).
            builder.AddAttribute(sequence + 7, "Uncontrolled", true);
            builder.AddAttribute(sequence + 8, "InputValueChanged", (Action<string?>)(v => UpdateBatchEditValue(editItem, editField, v ?? string.Empty)));
            builder.AddAttribute(sequence + 9, "ElementReferenceCaptured", (Action<ElementReference>)CaptureBatchEditInputRef);
            builder.AddAttribute(sequence + 10, "OnKeyDown", EventCallback.Factory.Create<KeyboardEventArgs>(this, e => HandleBatchEditKeyDown(editItem, editField, e)));
            builder.AddAttribute(sequence + 11, "ShowCalendarButton", col.OpenDateCalendarOnDoubleClick);
            builder.AddAttribute(sequence + 12, "CalendarButtonKeyDown", EventCallback.Factory.Create<KeyboardEventArgs>(this, e => HandleBatchDateCalendarButtonKeyDown(editItem, editField, e)));
            builder.CloseComponent();
        }
        else
        {
            // A multi-selection type-ahead owns fan-out on the server. Treating
            // its transient editor as client-buffered makes the browser wait for
            // an editor that deliberately is not mounted and drops the rapid
            // characters after the first one.
            var bulkFanOut = HasSingleCellBulkEditSelection();
            var effectiveTypingBehavior = bulkFanOut
                ? TextBoxTypingBehavior.ServerBacked
                : ResolvedTextEditorTypingBehavior;
            var useClientBuffer = effectiveTypingBehavior == TextBoxTypingBehavior.ClientBuffered;
            var inputType = GetEditorInputType(col);
            builder.SetKey(_batchEditGeneration);
            builder.OpenComponent<TextBoxControl>(sequence);
            builder.AddAttribute(sequence + 1, "InputType", inputType);
            builder.AddAttribute(sequence + 2, "CssClass",
                _batchEditInvalidFlash ? "fx-batch-input fx-batch-input-invalid" : "fx-batch-input");
            builder.AddAttribute(sequence + 3, "Value", _batchEditValue);
            // Uncontrolled: the DOM owns the text while typing so parent
            // re-renders cannot revert characters or reset the caret. The
            // opt-in client buffer also keeps ordinary keys off the circuit.
            builder.AddAttribute(sequence + 15, "Uncontrolled", true);
            // Server-applied keys (the pre-attach relay) reach the DOM only through
            // setBatchEditorValue, which yields to text the user typed meanwhile; a
            // render-driven re-seed would be a second, unguarded write over it.
            builder.AddAttribute(sequence + 19, "ReseedOnOutsideChange", false);
            builder.AddAttribute(sequence + 4, "style", GetEditorInputStyle(col));
            if (col.Type == ColumnType.Number && !col.ShowNumericSpinner)
                builder.AddAttribute(sequence + 5, "inputmode", "decimal");
            if (col.MaxLength.HasValue && col.MaxLength.Value > 0)
                builder.AddAttribute(sequence + 6, "MaxLength", col.MaxLength.Value);
            builder.AddAttribute(sequence + 18, "TypingBehavior", effectiveTypingBehavior);
            // The browser clips an over-long paste before the server sees it, so the
            // editor reports the loss and the host can say so out loud.
            if (col.MaxLength is > 0 && EventsRef?.CellValueTruncated.HasDelegate == true)
            {
                var truncItem = editItem;
                var truncCol = col;
                builder.AddAttribute(sequence + 17, "OnPasteTruncated",
                    EventCallback.Factory.Create<(int PastedLength, int MaxLength)>(this, async info =>
                        await EventsRef.CellValueTruncated.InvokeAsync(new CellValueTruncatedArgs<TValue>
                        {
                            Data = truncItem,
                            ColumnName = truncCol.Field ?? "",
                            HeaderText = string.IsNullOrWhiteSpace(truncCol.HeaderText) ? (truncCol.Field ?? "") : truncCol.HeaderText,
                            PastedLength = info.PastedLength,
                            MaxLength = info.MaxLength,
                        })));
            }
            // Printable keys and Backspace/Delete stay in the browser: the editor is
            // uncontrolled and HandleBatchEditKeyDown ignores typing keys.
            if (!useClientBuffer)
                builder.AddAttribute(sequence + 16, "TypingKeysStayLocal", true);
            builder.AddAttribute(sequence + 13, "InputValueChanged", (Action<string?>)(value =>
            {
                if (!useClientBuffer || _clientBufferedTypingUnattached)
                    _textEditorServerInputCallbacks++;
                UpdateBatchEditValue(editItem, editField, value ?? string.Empty);
            }));
            if (useClientBuffer)
            {
                builder.AddAttribute(sequence + 7, "OnKeyDown", EventCallback.Factory.Create<KeyboardEventArgs>(this, async e =>
                {
                    // An attached browser buffer never dispatches a typing key, so one
                    // arriving here means the editor silently fell back to per-character
                    // server events; count it as the server traffic it is.
                    if (IsBrowserOwnedTypingKey(e))
                    {
                        _clientBufferedTypingUnattached = true;
                        _textEditorServerKeyDownCallbacks++;
                    }
                    else
                    {
                        _textEditorClientBufferedCommitCallbacks++;
                    }
                    await HandleBatchEditKeyDown(editItem, editField, e);
                }));
                builder.AddAttribute(sequence + 8, "OnBlur", EventCallback.Factory.Create(this, async () =>
                {
                    _textEditorClientBufferedCommitCallbacks++;
                    await CommitBatchEdit(editItem, editField);
                }));
            }
            else
            {
                builder.AddAttribute(sequence + 14, "ValueChanged", EventCallback.Factory.Create<string?>(this, value =>
                {
                    _textEditorServerValueChangedCallbacks++;
                    UpdateBatchEditValue(editItem, editField, value ?? string.Empty);
                }));
                builder.AddAttribute(sequence + 7, "onkeydown", EventCallback.Factory.Create<KeyboardEventArgs>(this, async e =>
                {
                    _textEditorServerKeyDownCallbacks++;
                    await HandleBatchEditKeyDown(editItem, editField, e);
                }));
                builder.AddAttribute(sequence + 8, "onblur", EventCallback.Factory.Create(this, async () =>
                {
                    _textEditorServerBlurCallbacks++;
                    await CommitBatchEdit(editItem, editField);
                }));
            }
            builder.AddAttribute(sequence + 12, "ElementReferenceCaptured", (Action<ElementReference>)CaptureBatchEditInputRef);
            builder.CloseComponent();
        }

        if (col.ShowEditButton && !col.AlwaysShowEditButton)
        {
            var ebItem = item;
            var ebCol = col;
            builder.OpenElement(sequence + 40, "button");
            builder.AddAttribute(sequence + 41, "type", "button");
            builder.AddAttribute(sequence + 42, "class", "fx-cell-edit-btn");
            builder.AddAttribute(sequence + 43, "tabindex", "-1");
            builder.AddAttribute(sequence + 44, "onmousedown", EventCallback.Factory.Create<MouseEventArgs>(this, _ => { }));
            builder.AddEventPreventDefaultAttribute(sequence + 45, "onmousedown", true);
            builder.AddEventStopPropagationAttribute(sequence + 46, "onmousedown", true);
            builder.AddAttribute(sequence + 47, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, _ => HandleEditButtonClick(ebItem, ebCol)));
            builder.AddEventStopPropagationAttribute(sequence + 48, "onclick", true);
            builder.AddContent(sequence + 49, string.IsNullOrWhiteSpace(col.EditButtonText) ? "..." : col.EditButtonText);
            builder.CloseElement();
        }
    }

    private async Task<bool> CommitBatchEdit(bool deferTrailingNewRowEnsure = false)
    {
        if (_batchEditItem == null || string.IsNullOrEmpty(_batchEditField)) return true;

        var primary = _batchEditItem;
        var field = _batchEditField;
        var selectedItemsBeforeCommit = _selectedItems.ToList();
        var selectedCellsBeforeCommit = _selectedCells.ToList();
        var batchEditColumn = ResolveBatchEditColumn(field);
        var currentValue = _batchEditValue ?? "";
        var newValue = ApplyColumnMaxLength(currentValue, batchEditColumn);
        if (batchEditColumn?.Type == ColumnType.Date)
        {
            if (string.IsNullOrWhiteSpace(newValue))
            {
                _validationStatusMessage = null;
            }
            else if (ParseBatchEditDateValue(newValue) is { } parsedDate)
            {
                // Date cells accept compact keyboard entry (for example,
                // 020226 or 08202026) and commit the normal formatted date value.
                newValue = FormatBatchEditDateValue(parsedDate);
                _validationStatusMessage = null;
            }
            else
            {
                _validationStatusMessage = "Invalid date. Use MM/DD/YYYY, MMDDYYYY, or MMDDYY.";
            }
        }
        var resolvedValue = newValue;
        string? validationMessage = null;
        if (_batchEditDirty
            && !TryResolveRequiredEditValue(batchEditColumn, primary, newValue, out resolvedValue, out validationMessage))
        {
            _validationStatusMessage = validationMessage;
            _batchEditValue = newValue;
            _pendingBatchEditFocus = true;
            _pendingBatchEditSelectAll = true;
            _pendingBatchEditClientX = null;
            _batchEditHostKeyHandoffOpen = true;

            // VB6 ValidateEdit Cancel=True parity: the cursor STAYS on the
            // invalid cell. The gesture that triggered this commit may have
            // already moved _activeCell, leaving the editor on one row while
            // the active-cell cue sat on the clicked row. Snap it back.
            var rejectRowIndex = ResolveRowIndex(primary, _batchEditRowIndex);
            var rejectColIndex = ResolveVisibleColumnIndex(field);
            if (rejectColIndex >= 0)
            {
                SetActiveCell(rejectRowIndex, rejectColIndex);
                RememberKeyboardNavigationSource(primary, rejectRowIndex, rejectColIndex);
            }

            await InvokeAsync(StateHasChanged);

            if (_batchDropdownEditorRef != null)
                await _batchDropdownEditorRef.FocusAsync();
            else
                await ApplyPendingBatchEditFocusAsync();

            return false;
        }

        if (_batchEditDirty)
        {
            newValue = resolvedValue;
            _validationStatusMessage = null;
        }

        if (!string.Equals(newValue, currentValue, StringComparison.Ordinal))
            _batchEditValue = newValue;

        // ── Build the fan-out target list ─────────────────────────────────
        // Only fan out across the multi-selection when the user actually
        // touched the input (_batchEditDirty). Without this guard, any
        // CommitBatchEdit that fires between StartBatchEdit and the user's
        // first keystroke (Blazor blur cascade on render, focus-shift
        // round-trip when the <input> first paints, etc.) would propagate
        // the cell's PRE-EDIT value across every selected row — exactly
        // the regression where clicking an editable cell visibly rewrote
        // sibling rows to the clicked row's existing value.
        //
        // Two-stage protection against stale references when we do fan out:
        // (1) Collect "live" selected items — those that are BOTH in the
        //     current DataSource AND in _selectedItems. Drop stale refs.
        // (2) Only fan out when the edited row itself is selected. A single
        //     selected row that differs from the editor row is a navigation
        //     race/stale selection, not a mass-edit request.
        var live = new HashSet<TValue>();
        if (_batchEditDirty && DataSource != null)
        {
            foreach (var d in DataSource)
                if (_selectedItems.Contains(d))
                    live.Add(d);
        }

        List<TValue>? cellMassEditTargets = null;
        if (_batchEditDirty && SingleCellColumnMassEditEnabled)
        {
            if (batchEditColumn != null)
                cellMassEditTargets = ResolveSingleCellColumnMassEditTargets(primary, batchEditColumn);
        }

        List<TValue> targets;
        if (cellMassEditTargets is { Count: > 1 })
        {
            targets = cellMassEditTargets;
        }
        else if (_batchEditDirty && live.Count > 1 && live.Contains(primary))
        {
            targets = new List<TValue> { primary };
            foreach (var sel in live)
                if (!EqualityComparer<TValue>.Default.Equals(sel, primary))
                    targets.Add(sel);
        }
        else
        {
            targets = new List<TValue> { primary };
        }

        // Per-row predicate: fan-out silently skips locked rows (VB6 multi-row
        // ValidateEdit parity); the primary already passed TryStartBatchEdit.
        targets.RemoveAll(t => !IsCellEditableForItem(t, batchEditColumn));

        if (_batchEditDirty)
        {
            foreach (var target in targets)
            {
                if (!TryValidateBatchProperty(target, field, newValue, out var batchValidationMessage))
                {
                    await RejectBatchValidationAsync(primary, field, batchValidationMessage);
                    return false;
                }
            }
        }

        var shouldEnsureTrailingNewRow = false;
        if (cellMassEditTargets is { Count: > 1 } && EventsRef?.OnTypeAheadCommit.HasDelegate == true)
        {
            await EventsRef.OnTypeAheadCommit.InvokeAsync(new TypeAheadCommitArgs<TValue>
            {
                SelectedItems = targets,
                ColumnName = field,
                Value = newValue
            });
            LogGridCellSave(field, newValue, targets.Count);
            RecordGridMultiSelectEditGraph(
                editMode: "BatchCellEditor",
                field: field,
                newValue: newValue,
                selectedRowCount: selectedItemsBeforeCommit.Count,
                selectedCellCount: selectedCellsBeforeCommit.Count,
                targetRowCount: targets.Count,
                updatedCellCount: targets.Count);
        }
        else
        {
            var committedAnyCell = false;
            foreach (var item in targets)
            {
                // Compare via raw object value, not stringified — formatted display
                // ("5.00") would fail string-equality against the user's typed "5"
                // even though they're the same number.
                var oldValueObj = GetPropertyValue(item, field);
                var oldValueStr = oldValueObj?.ToString() ?? "";
                var changed = !string.Equals(oldValueStr, newValue, StringComparison.Ordinal);
                var shouldRaiseCellSave = changed || _batchEditDirty;

                if (changed)
                    SetPropertyValue(item, field, newValue);
                if (shouldRaiseCellSave)
                    committedAnyCell = true;

                // Fire OnCellSave for a real value change, or for an editor the
                // user actually touched. Do not fire a no-dirty/no-change blur:
                // hosts such as FDBGrid write the supplied Value into dynamic
                // dictionary rows, so a stale blank editor value can otherwise
                // overwrite a cell while focus is merely moving.
                if (shouldRaiseCellSave && EventsRef?.OnCellSave.HasDelegate == true)
                {
                    await EventsRef.OnCellSave.InvokeAsync(new CellSaveArgs<TValue>
                    {
                        Data = item,
                        ColumnName = field,
                        Value = newValue
                    });
                }
            }

            if (committedAnyCell)
            {
                LogGridCellSave(field, newValue, targets.Count);
                if (targets.Count > 1 || selectedItemsBeforeCommit.Count > 1 || selectedCellsBeforeCommit.Count > 1)
                {
                    RecordGridMultiSelectEditGraph(
                        editMode: "BatchCellEditor",
                        field: field,
                        newValue: newValue,
                        selectedRowCount: selectedItemsBeforeCommit.Count,
                        selectedCellCount: selectedCellsBeforeCommit.Count,
                        targetRowCount: targets.Count,
                        updatedCellCount: targets.Count);
                }
            }

            shouldEnsureTrailingNewRow = committedAnyCell;
        }

        RestoreMultiSelectionAfterBatchCommit(selectedItemsBeforeCommit, selectedCellsBeforeCommit);

        _lastCommittedBatchEditItem = primary;
        _lastCommittedBatchEditRowIndex = _batchEditRowIndex;
        _lastCommittedBatchEditField = field;

        _batchEditItem = default;
        _batchEditRowIndex = -1;
        _batchEditField = null;
        _batchEditValue = null;
        _batchEditDirty = false;
        _batchEditReplaceOnFirstInput = false;
        _batchDropdownOpenOnRender = false;
        _batchDropdownEditorRef = null;
        ClearMouseDownClosedDropdownOpenSuppression();
        ClearBatchDropdownTypeSelectBuffer();
        _pendingBatchEditFocus = false;
        _pendingBatchEditSelectAll = false;
        _batchEditHostKeyHandoffOpen = false;
        _pendingBatchEditScrollIntoView = false;

        if (shouldEnsureTrailingNewRow)
            await EnsureTrailingNewRowAfterBatchCommitAsync(deferTrailingNewRowEnsure);
        else if (!deferTrailingNewRowEnsure)
            await FlushDeferredTrailingNewRowEnsureAsync();

        return true;
    }

    private void RestoreMultiSelectionAfterBatchCommit(
        IReadOnlyList<TValue> selectedItemsBeforeCommit,
        IReadOnlyList<(int RowIndex, int CellIndex)> selectedCellsBeforeCommit)
    {
        if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
        {
            if (selectedCellsBeforeCommit.Count <= 1)
                return;

            var maxRowIndex = DataSource?.Count() - 1 ?? -1;
            _selectedCells.Clear();
            foreach (var cell in selectedCellsBeforeCommit)
            {
                if (cell.RowIndex >= 0 && (maxRowIndex < 0 || cell.RowIndex <= maxRowIndex))
                    _selectedCells.Add(cell);
            }
            _selectedItems.Clear();
            return;
        }

        if (selectedItemsBeforeCommit.Count <= 1)
            return;

        var liveItems = DataSource != null
            ? new HashSet<TValue>(DataSource)
            : null;

        _selectedItems.Clear();
        foreach (var item in selectedItemsBeforeCommit)
        {
            if (liveItems == null || liveItems.Contains(item))
                _selectedItems.Add(item);
        }
    }

    private async Task EnsureTrailingNewRowAfterBatchCommitAsync(bool deferTrailingNewRowEnsure)
    {
        if (deferTrailingNewRowEnsure)
        {
            _deferredTrailingNewRowEnsureRequested = true;
            return;
        }

        _deferredTrailingNewRowEnsureRequested = false;
        await EnsureTrailingNewRowIfNeededAsync();
    }

    private async Task FlushDeferredTrailingNewRowEnsureAsync()
    {
        if (!_deferredTrailingNewRowEnsureRequested)
            return;

        _deferredTrailingNewRowEnsureRequested = false;
        await EnsureTrailingNewRowIfNeededAsync();
    }

    private bool IsActiveBatchEditSource(TValue item, string? field)
    {
        return _batchEditItem != null
            && !string.IsNullOrWhiteSpace(_batchEditField)
            && !string.IsNullOrWhiteSpace(field)
            && EqualityComparer<TValue>.Default.Equals(_batchEditItem, item)
            && string.Equals(_batchEditField, field, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsBatchEditingDifferentCell(TValue item, GridColumn? col)
    {
        return _batchEditItem != null
            && !string.IsNullOrWhiteSpace(_batchEditField)
            && !IsActiveBatchEditSource(item, col?.Field);
    }

    private Task<bool> CommitBatchEdit(TValue item, string? field)
    {
        return IsActiveBatchEditSource(item, field)
            ? CommitBatchEdit()
            : Task.FromResult(true);
    }

    private static DateTime? ParseBatchEditDateValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        var compactFormats = new[] { "MMddyyyy", "MMddyy", "yyyyMMdd" };
        if (DateTime.TryParseExact(trimmed, compactFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var compact))
        {
            return compact;
        }

        return DateTime.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.None, out var current)
            || DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out current)
            ? current
            : null;
    }

    private static string FormatBatchEditDateValue(DateTime? value)
        => value.HasValue ? value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty;

    private GridColumn? ResolveBatchEditColumn(string? field)
    {
        if (string.IsNullOrWhiteSpace(field))
            return null;

        return VisibleColumns.FirstOrDefault(c =>
            string.Equals(c.Field, field, StringComparison.OrdinalIgnoreCase));
    }

    private static string ApplyColumnMaxLength(string value, GridColumn? col)
    {
        var maxLength = col?.MaxLength;
        return maxLength is > 0 && value.Length > maxLength.Value
            ? value[..maxLength.Value]
            : value;
    }

    // ── Batch-editor focus application (owner editor fix 2026-07-24) ──────
    // The editor's ElementReference is captured in TextBoxControl's OWN
    // OnAfterRender, which can run AFTER the grid's OnAfterRender consumed the
    // pending-focus flag — the JS then received a null element, silently
    // no-oped, and the editor NEVER got focus (all further typing hit the grid
    // host and was dropped: "type 4000, only 4 lands"). Focus is now applied by
    // whichever happens LAST — the grid's render pass or the ref capture
    // (CaptureBatchEditInputRef) — and the pending flags survive until a REAL
    // attempt ran against a captured element. The in-flight latch stops
    // re-entry from renders during the await; HandleBatchEditKeyDown clears
    // _pendingBatchEditFocus the moment a key demonstrably arrives via the
    // focused editor, so input-originated keys are never double-applied.
    private void CaptureBatchEditInputRef(ElementReference er)
    {
        _batchEditInputRef = er;
        // Relay keys can be processed BEFORE this capture (the push no-ops with
        // no ref), and the date editor's mount snapshot only renders parseable
        // values — flush the buffered text into the fresh input so a character
        // typed during the mount round-trip is never lost.
        if (_batchEditDirty)
            _ = InvokeAsync(PushBatchEditorDomValueAsync);
        if (_pendingBatchEditFocus && !_batchEditFocusInFlight)
            _ = InvokeAsync(ApplyPendingBatchEditFocusAsync);
    }

    private async Task ApplyPendingBatchEditFocusAsync()
    {
        if (!_pendingBatchEditFocus || string.IsNullOrEmpty(_batchEditField) || _batchEditFocusInFlight)
            return;

        // Editor not mounted/captured yet — keep the flags armed; the capture
        // callback re-invokes this method as soon as the reference exists.
        if (string.IsNullOrEmpty(_batchEditInputRef.Id))
            return;

        _batchEditFocusInFlight = true;
        var selectAll = _pendingBatchEditSelectAll;
        var clientX = _pendingBatchEditClientX;
        var scrollIntoView = _pendingBatchEditScrollIntoView;
        _pendingBatchEditClientX = null;
        _pendingBatchEditScrollIntoView = false;

        try
        {
            // Programmatic edit (host "New row" / BeginEditCellAsync): focus the
            // input and LET the browser scroll it into view (pure Blazor, no JS
            // scrollIntoView; the sticky header stays visible through the scroll).
            if (scrollIntoView)
            {
                try { await _batchEditInputRef.FocusAsync(preventScroll: false); }
                catch { /* best-effort: cell may have re-rendered away */ }
                return;
            }

            try
            {
                _gridJsModule ??= await ImportGridJsModuleAsync();

                if (selectAll)
                {
                    await _gridJsModule.InvokeVoidAsync("selectAllInputContents", _batchEditInputRef);
                }
                else
                {
                    await _gridJsModule.InvokeVoidAsync("focusInputAtClientX", _batchEditInputRef, clientX);
                }
            }
            catch (Exception)
            {
                try { await _batchEditInputRef.FocusAsync(preventScroll: true); }
                catch { /* best-effort */ }
                // Best-effort: if the module can't be imported the user still
                // gets a normal caret and can click into the input.
            }
        }
        finally
        {
            // A real attempt ran against a captured element: from here on keys
            // reach the input itself — stop the pending-editor key routing.
            _pendingBatchEditFocus = false;
            _pendingBatchEditSelectAll = false;
            _batchEditFocusInFlight = false;
        }
    }

    /// <summary>Keys an attached client-side typing buffer keeps in the browser.</summary>
    private static bool IsBrowserOwnedTypingKey(KeyboardEventArgs e)
    {
        if (e.CtrlKey || e.AltKey || e.MetaKey || string.IsNullOrEmpty(e.Key))
            return false;

        return e.Key is { Length: 1 }
            || string.Equals(e.Key, "Backspace", StringComparison.Ordinal)
            || string.Equals(e.Key, "Delete", StringComparison.Ordinal);
    }

    /// <summary>Returns text-editor transport counters for this grid instance.</summary>
    public GridTextEditingDiagnosticsSnapshot GetTextEditingDiagnosticsSnapshot() =>
        new(
            _textEditorServerInputCallbacks,
            _textEditorServerValueChangedCallbacks,
            _textEditorServerKeyDownCallbacks,
            _textEditorServerBlurCallbacks,
            _textEditorClientBufferedCommitCallbacks);

    /// <summary>Clears text-editor transport counters for this grid instance.</summary>
    public void ResetTextEditingDiagnostics()
    {
        _textEditorServerInputCallbacks = 0;
        _textEditorServerValueChangedCallbacks = 0;
        _textEditorServerKeyDownCallbacks = 0;
        _textEditorServerBlurCallbacks = 0;
        _textEditorClientBufferedCommitCallbacks = 0;
    }

    private void UpdateBatchEditValue(TValue item, string? field, ChangeEventArgs e)
    {
        UpdateBatchEditValue(item, field, e.Value?.ToString() ?? string.Empty);
    }

    private void UpdateBatchEditValue(TValue item, string? field, string incomingValue)
    {
        if (!IsActiveBatchEditSource(item, field))
            return;

        if (_batchEditReplaceOnFirstInput)
        {
            incomingValue = ResolveFirstInputReplacement(_batchEditValue ?? "", incomingValue);
            _batchEditReplaceOnFirstInput = false;
        }

        incomingValue = ApplyColumnMaxLength(incomingValue, ResolveBatchEditColumn(field));
        _batchEditValue = incomingValue;
        // Only typed input flips the dirty flag — auto-fired commits that
        // happen before the user actually changes anything (Blazor blur
        // cascade, focus-shift round-trips, etc.) must NOT propagate the
        // pre-edit value across the multi-selection. See CommitBatchEdit.
        _batchEditDirty = true;
    }

    private static string ResolveFirstInputReplacement(string previousValue, string incomingValue)
    {
        if (string.IsNullOrEmpty(previousValue) || string.Equals(previousValue, incomingValue, StringComparison.Ordinal))
            return incomingValue;

        var prefixLength = 0;
        while (prefixLength < previousValue.Length
            && prefixLength < incomingValue.Length
            && previousValue[prefixLength] == incomingValue[prefixLength])
        {
            prefixLength++;
        }

        var suffixLength = 0;
        while (suffixLength < previousValue.Length - prefixLength
            && suffixLength < incomingValue.Length - prefixLength
            && previousValue[previousValue.Length - 1 - suffixLength] == incomingValue[incomingValue.Length - 1 - suffixLength])
        {
            suffixLength++;
        }

        var insertedLength = incomingValue.Length - prefixLength - suffixLength;
        if (insertedLength > 0)
            return incomingValue.Substring(prefixLength, insertedLength);

        return incomingValue.Length < previousValue.Length ? string.Empty : incomingValue;
    }

    private async Task HandleBatchEditKeyDown(TValue sourceItem, string? sourceField, KeyboardEventArgs e)
    {
        // A key arriving via the editor's OWN handler proves the input has DOM
        // focus — stop the host-level pending-editor key routing immediately so
        // the same keystroke (which also bubbles to the grid host's onkeydown)
        // is never applied twice (owner editor fix 2026-07-24).
        _pendingBatchEditFocus = false;
        _batchEditHostKeyHandoffOpen = false;

        if (!IsActiveBatchEditSource(sourceItem, sourceField))
            return;

        if (IsEditorOwnedTypingKey(e))
        {
            _suppressNextRenderOnce = true;
            return;
        }

        if (await TryCommitBatchEditAndExtendSelectionWithShiftArrowAsync(e))
            return;

        if (_batchEditItem != null
            && !string.IsNullOrWhiteSpace(_batchEditField)
            && BatchEditorOwnsHorizontalArrowKeys(sourceItem, sourceField)
            && IsNativeEditorCaretNavigationKey(e))
        {
            var shouldLeaveEditor = await ShouldNavigateOutOfBatchEditorOnHorizontalArrowAsync(e);
            if (!shouldLeaveEditor)
                return;
        }

        var isHorizontalNavigation = TryGetHorizontalKeyboardNavigation(e, out var backwards, out var allowRowWrap);
        var isVerticalNavigation = TryGetVerticalKeyboardNavigation(e, out var rowDelta);
        var isScrollNavigation = TryGetScrollKeyboardNavigation(e, out var scrollKey);
        var deferTabMoveToGridHost = isHorizontalNavigation
            && e.Key == "Tab"
            && !UsesClientBufferedTextEditing
            && ResolveBatchEditColumn(sourceField) is { } sourceColumn
            && !HasEditOptions(sourceColumn, sourceItem);

        if (isHorizontalNavigation || isVerticalNavigation || isScrollNavigation)
        {
            var hasLiveEdit = _batchEditItem != null && !string.IsNullOrWhiteSpace(_batchEditField);
            var item = hasLiveEdit ? _batchEditItem : default;
            var rowIndex = hasLiveEdit ? _batchEditRowIndex : -1;
            var colIndex = hasLiveEdit ? ResolveVisibleColumnIndex(_batchEditField) : -1;

            if (hasLiveEdit)
            {
                if (!await CommitBatchEdit())
                    return;
            }
            else if (!TryResolveActiveCellNavigationSource(ref item, ref rowIndex, ref colIndex)
                && !TryResolveLastCommittedNavigationSource(ref item, ref rowIndex, ref colIndex))
            {
                if (!isScrollNavigation
                    || !TryResolveKeyboardNavigationSource(scrollKey is GridScrollNavigationKey.PageUp or GridScrollNavigationKey.Home, out var selectedItem, out rowIndex, out colIndex))
                {
                    await InvokeAsync(StateHasChanged);
                    return;
                }

                item = selectedItem;
            }

            if (item != null && colIndex >= 0)
            {
                RememberKeyboardNavigationSource(item, rowIndex, colIndex);
                // Text/date editor keydown bubbles to the grid host. Let this
                // handler commit and preserve the source cell, then let the host
                // perform the one Tab move. Moving here as well skips a column.
                // Dropdown editors stop propagation, so they retain this path.
                if (deferTabMoveToGridHost)
                {
                    await FocusGridHostAsync();
                    return;
                }

                if (isScrollNavigation)
                    await NavigateByScrollKeyFromActiveCellAsync(scrollKey);
                else if (isVerticalNavigation)
                    await NavigateToVerticalEditTargetAsync(item, rowIndex, colIndex, rowDelta);
                else
                    await NavigateToAdjacentEditTargetAsync(item, rowIndex, colIndex, backwards, allowRowWrap);

                await FocusGridHostAsync();
            }
            else
            {
                await InvokeAsync(StateHasChanged);
            }
        }
        else if (e.Key == "Enter" || e.Key == "NumpadEnter")
        {
            // ServerBacked TEXT editors do not stop keydown propagation (pages
            // need Ctrl+S etc. from an open editor), so THIS SAME keypress also
            // reaches HandleKeyDown, where EditOnEnterKey would instantly
            // re-open the editor on the just-committed cell: Enter looked like
            // it did nothing, arrows stayed inside the editor, and every press
            // re-committed. Arm the one-shot BEFORE any await — the host's
            // bubbled dispatch can interleave at every await point on the
            // circuit's sync context. ONLY for editors whose keydown actually
            // bubbles: dropdown and date editors stop propagation, so their
            // armed flag would never be consumed and would silently eat the
            // user's NEXT genuine Enter. "ServerBacked" must be the editor's
            // EFFECTIVE mode: a bulk fan-out editor is forced ServerBacked
            // even on a ClientBuffered grid.
            var bubblingCol = ResolveBatchEditColumn(sourceField);
            var editorIsServerBacked =
                ResolvedTextEditorTypingBehavior != TextBoxTypingBehavior.ClientBuffered
                || HasSingleCellBulkEditSelection();
            if (editorIsServerBacked
                && bubblingCol != null
                && !HasEditOptions(bubblingCol, sourceItem)
                && bubblingCol.Type != ColumnType.Date)
            {
                _suppressNextHostEnterEditOpen = true;
            }
            var item = _batchEditItem;
            var rowIndex = _batchEditRowIndex;
            var colIndex = ResolveVisibleColumnIndex(_batchEditField);
            if (!await CommitBatchEdit())
            {
                // VB6 ENTER on an entry that fails the required-list check
                // (MMain.ValidateField miss → MsgBox → Cancel): the typed text
                // is DISCARDED and control returns to the grid with the cursor
                // on the cell — the entry never sticks and the user is never
                // trapped in the editor. The pill is the web's MsgBox; per the
                // owner spec the refused text first FLASHES red for ~2s so the
                // user sees what was rejected, then it is discarded.
                if (_validationStatusMessage != null && _batchEditItem != null)
                {
                    var pillMessage = _validationStatusMessage;
                    var flashItem = _batchEditItem;
                    var flashField = _batchEditField;
                    _batchEditInvalidFlash = true;
                    await InvokeAsync(StateHasChanged);
                    await Task.Delay(2000);
                    _batchEditInvalidFlash = false;
                    // The user may have Escaped or re-targeted during the
                    // flash — only discard the edit that was flashed.
                    if (flashItem == null || string.IsNullOrEmpty(flashField)
                        || !IsBatchEditing(flashItem, flashField))
                    {
                        await InvokeAsync(StateHasChanged);
                        return;
                    }
                    await CancelActiveBatchEditAsync();
                    _validationStatusMessage = pillMessage;
                    await InvokeAsync(StateHasChanged);
                }
                return;
            }
            if (item != null && colIndex >= 0)
            {
                if (EnterAdvancesToNextCell && !e.ShiftKey)
                {
                    // Same walk as Tab: commit landed above, now advance to the
                    // next editable cell (wrapping rows) and open its editor.
                    RememberKeyboardNavigationSource(item, rowIndex, colIndex);
                    await NavigateToAdjacentEditTargetAsync(item, rowIndex, colIndex, backwards: false, allowRowWrap: true);
                    await FocusGridHostAsync();
                    await InvokeAsync(StateHasChanged);
                    return;
                }

                SetActiveCell(rowIndex, colIndex);
                RememberKeyboardNavigationSource(item, rowIndex, colIndex);
                _lastSelectedCell = (rowIndex, colIndex);
                _lastSelectedItem = item;
                _lastSelectedRowIndex = rowIndex;
                _pendingActiveCellScrollIntoView = true;
                await FocusGridHostAsync();
            }
            await InvokeAsync(StateHasChanged);
        }
        else if (e.Key == "Escape")
        {
            await CancelActiveBatchEditAsync();
        }
    }

    /// <summary>Cancel the open batch edit without saving and put the cursor back
    /// on the canceled cell (VB6: Escape leaves .Row/.Col on the cell). Shared by
    /// the editor's own Escape branch and the grid-host Escape fallback — the
    /// latter is what frees an editor whose commit keeps failing list validation
    /// while DOM focus sits on the host instead of the input.</summary>
    private async Task CancelActiveBatchEditAsync()
    {
        var item = _batchEditItem;
        var rowIndex = _batchEditRowIndex;
        var colIndex = ResolveVisibleColumnIndex(_batchEditField);

        _validationStatusMessage = null;
        _batchEditItem = default;
        _batchEditRowIndex = -1;
        _batchEditField = null;
        _batchEditValue = null;
        _batchEditReplaceOnFirstInput = false;
        _batchDropdownOpenOnRender = false;
        _batchDropdownEditorRef = null;
        ClearBatchDropdownTypeSelectBuffer();
        _pendingBatchEditFocus = false;
        _pendingBatchEditSelectAll = false;
        _pendingBatchEditClientX = null;
        _batchEditHostKeyHandoffOpen = false;
        _pendingBatchEditScrollIntoView = false;

        // A rejected commit (validation pill) may have left _activeCell on the
        // cell the user clicked while the editor stayed put — cancel restores
        // the cursor to the canceled cell, same as the Enter path above.
        if (item != null && colIndex >= 0)
        {
            SetActiveCell(rowIndex, colIndex);
            RememberKeyboardNavigationSource(item, rowIndex, colIndex);
            _lastSelectedCell = (rowIndex, colIndex);
            _lastSelectedItem = item;
            _lastSelectedRowIndex = rowIndex;
        }

        // The render tears down the focused input — without an explicit
        // refocus the browser drops focus to BODY and every following
        // arrow key scrolls the page instead of navigating (the commit
        // path above already refocuses).
        await FocusGridHostAsync();
        await InvokeAsync(StateHasChanged);
    }

    private async Task HandleBatchDateCalendarButtonKeyDown(TValue sourceItem, string? sourceField, KeyboardEventArgs e)
    {
        if (e.Key != "Tab" || !IsActiveBatchEditSource(sourceItem, sourceField))
            return;

        _pendingBatchEditFocus = false;
        var item = _batchEditItem;
        var rowIndex = _batchEditRowIndex;
        var colIndex = ResolveVisibleColumnIndex(_batchEditField);

        if (!await CommitBatchEdit())
            return;

        if (item == null || rowIndex < 0 || colIndex < 0)
        {
            await FocusGridHostAsync();
            await InvokeAsync(StateHasChanged);
            return;
        }

        RememberKeyboardNavigationSource(item, rowIndex, colIndex);
        await NavigateToAdjacentEditTargetAsync(item, rowIndex, colIndex, backwards: false, allowRowWrap: true);
        await FocusGridHostAsync();
    }

    private async Task<bool> TryCommitBatchEditAndExtendSelectionWithShiftArrowAsync(KeyboardEventArgs e)
    {
        if (!TryGetShiftArrowSelection(e, out _, out _))
            return false;

        var item = _batchEditItem;
        var rowIndex = _batchEditRowIndex;
        var colIndex = ResolveVisibleColumnIndex(_batchEditField);
        if (item == null || rowIndex < 0 || colIndex < 0)
            return false;

        if (!await CommitBatchEdit())
            return false;

        SetActiveCell(rowIndex, colIndex);
        RememberKeyboardNavigationSource(item, rowIndex, colIndex);
        _lastSelectedCell = (rowIndex, colIndex);
        _lastSelectedItem = item;
        _lastSelectedRowIndex = rowIndex;
        _keyboardRangeAnchorItem = item;
        _keyboardRangeAnchorCellIndex = colIndex;

        return await TryExtendSelectionWithShiftArrowAsync(e);
    }

    private bool TryResolveActiveCellNavigationSource(ref TValue? item, ref int rowIndex, ref int cellIndex)
    {
        if (!_activeCell.HasValue)
            return false;

        var activeRowIndex = _activeCell.Value.RowIndex;
        var activeCellIndex = _activeCell.Value.CellIndex;
        var activeItem = GetItemAtResolvedRowIndex(activeRowIndex);
        if (activeItem == null || activeCellIndex < 0)
            return false;

        item = activeItem;
        rowIndex = activeRowIndex;
        cellIndex = activeCellIndex;
        return true;
    }

    private bool TryResolveLastCommittedNavigationSource(ref TValue? item, ref int rowIndex, ref int cellIndex)
    {
        if (_lastCommittedBatchEditItem == null)
            return false;

        var committedCellIndex = ResolveVisibleColumnIndex(_lastCommittedBatchEditField);
        if (committedCellIndex < 0)
            return false;

        item = _lastCommittedBatchEditItem;
        rowIndex = _lastCommittedBatchEditRowIndex;
        cellIndex = committedCellIndex;
        return true;
    }

    private async Task<bool> NavigateFromActiveCellAsync(bool backwards, bool allowRowWrap)
    {
        if (_hasLastKeyboardNavigationSource
            && _lastKeyboardNavigationItem != null
            && _lastKeyboardNavigationCellIndex >= 0)
        {
            await NavigateToAdjacentEditTargetAsync(
                _lastKeyboardNavigationItem,
                _lastKeyboardNavigationRowIndex,
                _lastKeyboardNavigationCellIndex,
                backwards,
                allowRowWrap);
            return true;
        }

        if (!_activeCell.HasValue)
        {
            if (!TryResolveSelectedRowNavigationSource(backwards, out var selectedItem, out var selectedRowIndex, out var selectedCellIndex))
                return false;

            await NavigateToAdjacentEditTargetAsync(
                selectedItem,
                selectedRowIndex,
                selectedCellIndex,
                backwards,
                allowRowWrap);
            return true;
        }

        var item = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
        if (item == null)
            return false;

        await NavigateToAdjacentEditTargetAsync(
            item,
            _activeCell.Value.RowIndex,
            _activeCell.Value.CellIndex,
            backwards,
            allowRowWrap);
        return true;
    }

    private async Task<bool> NavigateVerticallyFromActiveCellAsync(int rowDelta)
    {
        if (_hasLastKeyboardNavigationSource
            && _lastKeyboardNavigationItem != null
            && _lastKeyboardNavigationCellIndex >= 0)
        {
            await NavigateToVerticalEditTargetAsync(
                _lastKeyboardNavigationItem,
                _lastKeyboardNavigationRowIndex,
                _lastKeyboardNavigationCellIndex,
                rowDelta);
            return true;
        }

        if (!_activeCell.HasValue)
        {
            if (!TryResolveSelectedRowNavigationSource(rowDelta < 0, out var selectedItem, out var selectedRowIndex, out var selectedCellIndex))
                return false;

            await NavigateToVerticalEditTargetAsync(selectedItem, selectedRowIndex, selectedCellIndex, rowDelta);
            return true;
        }

        var item = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
        if (item == null)
            return false;

        await NavigateToVerticalEditTargetAsync(
            item,
            _activeCell.Value.RowIndex,
            _activeCell.Value.CellIndex,
            rowDelta);
        return true;
    }

    private async Task<bool> NavigateByScrollKeyFromActiveCellAsync(GridScrollNavigationKey key)
    {
        if (key is GridScrollNavigationKey.Home or GridScrollNavigationKey.End)
            return await NavigateToGridEdgeAsync(key == GridScrollNavigationKey.End);

        var backwards = key == GridScrollNavigationKey.PageUp;
        if (!TryResolveKeyboardNavigationSource(backwards, out var item, out var rowIndex, out var cellIndex))
            return false;

        var visibleRows = GetKeyboardPageRowCount();
        var rowDelta = Math.Max(1, visibleRows - 1);
        if (backwards)
            rowDelta = -rowDelta;

        return await NavigateToRelativeRowEditTargetAsync(item, rowIndex, cellIndex, rowDelta);
    }

    private async Task<bool> NavigateToGridEdgeAsync(bool end)
    {
        var rows = GetKeyboardNavigationRowItems();
        var columns = VisibleColumns.ToList();
        if (rows.Count == 0 || columns.Count == 0)
            return false;

        if (!TryFindSelectableGridEdge(rows, columns, end, out var targetVisibleRowIndex, out var targetCellIndex))
            return false;

        var targetItem = rows[targetVisibleRowIndex];
        var targetResolvedRowIndex = ResolveRowIndex(targetItem, targetVisibleRowIndex);
        var targetColumn = columns[targetCellIndex];

        return await TryActivateKeyboardEditTargetAsync(
            targetItem,
            targetResolvedRowIndex,
            targetCellIndex,
            targetColumn,
            scrollIntoView: true,
            allowSelectionOnly: true,
            requestRender: false);
    }

    private async Task<bool> NavigateToRelativeRowEditTargetAsync(TValue currentItem, int currentRowIndex, int currentCellIndex, int rowDelta)
    {
        if (rowDelta == 0)
            return false;

        var rows = GetKeyboardNavigationRowItems();
        var columns = VisibleColumns.ToList();
        if (rows.Count == 0 || columns.Count == 0)
            return false;

        var displayRowIndex = ResolveKeyboardDisplayRowIndex(rows, currentItem, currentRowIndex);
        if (displayRowIndex < 0)
            return false;

        var targetVisibleRowIndex = Math.Clamp(displayRowIndex + rowDelta, 0, rows.Count - 1);
        var targetCellIndex = ResolvePreferredKeyboardNavigationCellIndex(columns, currentCellIndex);
        if (targetCellIndex < 0)
            return false;

        var targetItem = rows[targetVisibleRowIndex];
        var targetResolvedRowIndex = ResolveRowIndex(targetItem, targetVisibleRowIndex);
        var targetColumn = columns[targetCellIndex];

        return await TryActivateKeyboardEditTargetAsync(
            targetItem,
            targetResolvedRowIndex,
            targetCellIndex,
            targetColumn,
            scrollIntoView: true,
            allowSelectionOnly: true,
            requestRender: false);
    }

    private bool TryResolveKeyboardNavigationSource(bool backwards, out TValue item, out int rowIndex, out int cellIndex)
    {
        item = default!;
        rowIndex = -1;
        cellIndex = backwards ? VisibleColumns.Count() : -1;

        if (_hasLastKeyboardNavigationSource
            && _lastKeyboardNavigationItem != null
            && _lastKeyboardNavigationCellIndex >= 0)
        {
            item = _lastKeyboardNavigationItem;
            rowIndex = _lastKeyboardNavigationRowIndex;
            cellIndex = _lastKeyboardNavigationCellIndex;
            return true;
        }

        TValue? candidateItem = default;
        var candidateRowIndex = -1;
        var candidateCellIndex = -1;
        if (TryResolveActiveCellNavigationSource(ref candidateItem, ref candidateRowIndex, ref candidateCellIndex)
            || TryResolveLastCommittedNavigationSource(ref candidateItem, ref candidateRowIndex, ref candidateCellIndex))
        {
            if (candidateItem == null)
                return false;

            item = candidateItem;
            rowIndex = candidateRowIndex;
            cellIndex = candidateCellIndex;
            return true;
        }

        return TryResolveSelectedRowNavigationSource(backwards, out item, out rowIndex, out cellIndex);
    }

    private bool TryResolveSelectedRowNavigationSource(bool backwards, out TValue item, out int rowIndex, out int cellIndex)
    {
        item = default!;
        rowIndex = -1;
        cellIndex = backwards ? VisibleColumns.Count() : -1;

        var selected = _lastSelectedItem ?? _selectedItems.LastOrDefault();
        if (selected == null)
            return false;

        rowIndex = ResolveRowIndex(selected, _lastSelectedRowIndex ?? -1);
        if (rowIndex < 0)
            return false;

        item = selected;
        return true;
    }

    private async Task<bool> TryToggleActiveCheckboxAsync()
    {
        if (!_activeCell.HasValue)
            return false;

        var column = VisibleColumns.ElementAtOrDefault(_activeCell.Value.CellIndex);
        if (column == null || !CanToggleCheckboxColumn(column))
            return false;

        var item = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
        if (item == null)
            return false;

        if (!IsCellEditableForItem(item, column))
            return false;

        await HandleCheckboxToggle(item, column);
        return true;
    }

    private async Task NavigateToAdjacentEditTargetAsync(
        TValue currentItem,
        int currentRowIndex,
        int currentCellIndex,
        bool backwards,
        bool allowRowWrap)
    {
        if (ShowCheckboxColumn && backwards && currentCellIndex == 0)
        {
            await ActivateRowSelectionCellAsync(currentItem, currentRowIndex);
            return;
        }

        if (ShowCheckboxColumn && !backwards && allowRowWrap
            && currentCellIndex == FindLastKeyboardNavigationTargetColumnIndex(VisibleColumns.ToList()))
        {
            var rows = GetKeyboardNavigationRowItems();
            var displayIndex = ResolveKeyboardDisplayRowIndex(rows, currentItem, currentRowIndex);
            if (displayIndex >= 0 && displayIndex + 1 < rows.Count)
            {
                var nextItem = rows[displayIndex + 1];
                await ActivateRowSelectionCellAsync(nextItem, ResolveRowIndex(nextItem, displayIndex + 1));
                return;
            }
        }

        var cursorItem = currentItem;
        var cursorRowIndex = currentRowIndex;
        var cursorCellIndex = currentCellIndex;

        // A candidate can be vetoed by OnCellEdit. If so, keep walking in
        // displayed order instead of dropping focus out of the grid.
        while (TryFindAdjacentEditTarget(cursorItem, cursorRowIndex, cursorCellIndex, backwards, allowRowWrap,
                   out var targetItem, out var targetRowIndex, out var targetCellIndex, out var targetColumn))
        {
            if (await TryActivateKeyboardEditTargetAsync(
                    targetItem,
                    targetRowIndex,
                    targetCellIndex,
                    targetColumn,
                    allowSelectionOnly: true,
                    requestRender: false))
                return;

            cursorItem = targetItem;
            cursorRowIndex = targetRowIndex;
            cursorCellIndex = targetCellIndex;
        }

        if (allowRowWrap
            && !backwards
            && await TryAddNewRowOnLastCellExitAsync(currentItem, currentRowIndex, currentCellIndex))
            return;

        if (ExitGridOnTerminalTab
            && allowRowWrap
            && await FocusAdjacentOutsideGridAsync(backwards))
            return;

        await FocusGridHostAsync();
        await InvokeAsync(StateHasChanged);
    }

    private async Task<bool> FocusAdjacentOutsideGridAsync(bool backwards)
    {
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            return await _gridJsModule.InvokeAsync<bool>("focusAdjacentOutsideGrid", _gridHostElement, backwards);
        }
        catch
        {
            return false;
        }
    }

    private async Task NavigateToVerticalEditTargetAsync(TValue currentItem, int currentRowIndex, int currentCellIndex, int rowDelta)
    {
        if (rowDelta == 0)
            return;

        var cursorItem = currentItem;
        var cursorRowIndex = currentRowIndex;
        var cursorCellIndex = currentCellIndex;

        while (TryFindVerticalEditTarget(cursorItem, cursorRowIndex, cursorCellIndex, rowDelta,
                   out var targetItem, out var targetRowIndex, out var targetCellIndex, out var targetColumn))
        {
            if (await TryActivateKeyboardEditTargetAsync(
                    targetItem,
                    targetRowIndex,
                    targetCellIndex,
                    targetColumn,
                    allowSelectionOnly: true,
                    requestRender: false))
                return;

            cursorItem = targetItem;
            cursorRowIndex = targetRowIndex;
            cursorCellIndex = targetCellIndex;
        }

        await FocusGridHostAsync();
        await InvokeAsync(StateHasChanged);
    }

    private bool TryFindVerticalEditTarget(
        TValue currentItem,
        int currentRowIndex,
        int currentCellIndex,
        int rowDelta,
        out TValue targetItem,
        out int targetRowIndex,
        out int targetCellIndex,
        out GridColumn targetColumn)
    {
        targetItem = default!;
        targetRowIndex = -1;
        targetCellIndex = -1;
        targetColumn = default!;

        var columns = VisibleColumns.ToList();
        var rows = GetKeyboardNavigationRowItems();
        if (columns.Count == 0 || rows.Count == 0)
            return false;

        var displayRowIndex = ResolveKeyboardDisplayRowIndex(rows, currentItem, currentRowIndex);
        if (displayRowIndex < 0)
            return false;

        var preferredCellIndex = ResolvePreferredKeyboardNavigationCellIndex(columns, currentCellIndex);
        if (preferredCellIndex < 0)
            return false;

        var row = displayRowIndex + rowDelta;
        if (row < 0 || row >= rows.Count)
            return false;

        var candidate = columns[preferredCellIndex];
        if (!IsKeyboardNavigationTargetColumn(candidate))
            return false;

        targetItem = rows[row];
        targetRowIndex = ResolveRowIndex(targetItem, row);
        targetCellIndex = preferredCellIndex;
        targetColumn = candidate;
        return true;
    }

    private int ResolveKeyboardDisplayRowIndex(IReadOnlyList<TValue> rows, TValue currentItem, int currentRowIndex)
    {
        if (TryGetBlazorServerDisplayIndex(rows, currentItem, currentRowIndex, out var optimizedDisplayIndex))
            return optimizedDisplayIndex;

        var displayRowIndex = FindItemIndex(rows, currentItem);
        if (displayRowIndex >= 0)
            return displayRowIndex;

        var resolvedItem = GetItemAtResolvedRowIndex(currentRowIndex);
        return resolvedItem == null
            ? -1
            : FindItemIndex(rows, resolvedItem);
    }

    private static int FindItemIndex(IReadOnlyList<TValue> rows, TValue item)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (EqualityComparer<TValue>.Default.Equals(rows[i], item))
                return i;
        }

        return -1;
    }

    private int ResolvePreferredKeyboardNavigationCellIndex(IReadOnlyList<GridColumn> columns, int currentCellIndex)
    {
        return currentCellIndex >= 0
            && currentCellIndex < columns.Count
            && IsKeyboardNavigationTargetColumn(columns[currentCellIndex])
            ? currentCellIndex
            : columns.ToList().FindIndex(IsKeyboardNavigationTargetColumn);
    }

    private int FindLastKeyboardNavigationTargetColumnIndex(IReadOnlyList<GridColumn> columns)
    {
        for (var i = columns.Count - 1; i >= 0; i--)
        {
            if (IsKeyboardNavigationTargetColumn(columns[i]))
                return i;
        }

        return -1;
    }

    private bool TryFindSelectableGridEdge(IReadOnlyList<TValue> rows, IReadOnlyList<GridColumn> columns,
        bool end, out int rowIndex, out int cellIndex)
    {
        var step = end ? -1 : 1;
        if (CellSelectablePredicate == null || SelectionSettingsRef?.Mode != SelectionMode.Cell)
        {
            // No gate: the edge is the first/last navigable COLUMN of the first/last row,
            // the O(columns) lookup this replaced. Evaluated once per render.
            cellIndex = end
                ? FindLastKeyboardNavigationTargetColumnIndex(columns)
                : columns.ToList().FindIndex(IsKeyboardNavigationTargetColumn);
            rowIndex = end ? rows.Count - 1 : 0;
            return cellIndex >= 0 && rows.Count > 0;
        }
        for (var r = end ? rows.Count - 1 : 0; r >= 0 && r < rows.Count; r += step)
            for (var c = end ? columns.Count - 1 : 0; c >= 0 && c < columns.Count; c += step)
                if (IsKeyboardNavigationTargetColumn(columns[c]) && IsCellSelectable(rows[r], columns[c]))
                {
                    rowIndex = r;
                    cellIndex = c;
                    return true;
                }
        rowIndex = cellIndex = -1;
        return false;
    }

    private bool TryFindAdjacentEditTarget(
        TValue currentItem,
        int currentRowIndex,
        int currentCellIndex,
        bool backwards,
        bool allowRowWrap,
        out TValue targetItem,
        out int targetRowIndex,
        out int targetCellIndex,
        out GridColumn targetColumn)
    {
        targetItem = default!;
        targetRowIndex = -1;
        targetCellIndex = -1;
        targetColumn = default!;

        var columns = VisibleColumns.ToList();
        var rows = GetKeyboardNavigationRowItems();
        if (columns.Count == 0 || rows.Count == 0)
            return false;

        var displayRowIndex = rows.FindIndex(item =>
            EqualityComparer<TValue>.Default.Equals(item, currentItem));
        if (displayRowIndex < 0)
        {
            var resolvedItem = GetItemAtResolvedRowIndex(currentRowIndex);
            displayRowIndex = rows.FindIndex(item =>
                EqualityComparer<TValue>.Default.Equals(item, resolvedItem));
        }
        if (displayRowIndex < 0)
            return false;

        var row = displayRowIndex;
        var col = Math.Clamp(currentCellIndex, -1, columns.Count);
        var guard = rows.Count * columns.Count;

        for (var i = 0; i < guard; i++)
        {
            col += backwards ? -1 : 1;

            if (col < 0)
            {
                if (!allowRowWrap)
                    return false;
                row--;
                col = columns.Count - 1;
            }
            else if (col >= columns.Count)
            {
                if (!allowRowWrap)
                    return false;
                row++;
                col = 0;
            }

            if (row < 0 || row >= rows.Count)
                return false;

            var candidate = columns[col];
            if (!IsKeyboardNavigationTargetColumn(candidate))
                continue;

            targetItem = rows[row];
            targetRowIndex = ResolveRowIndex(targetItem, row);
            targetCellIndex = col;
            targetColumn = candidate;
            return true;
        }

        return false;
    }

    private async Task<bool> TryAddNewRowOnLastCellExitAsync(TValue currentItem, int currentRowIndex, int currentCellIndex)
    {
        return await TryAppendTrailingNewRowFromLastCellAsync(currentItem, currentRowIndex, currentCellIndex, beginEdit: true);
    }

    private async Task<bool> TryAppendTrailingNewRowFromLastCellAsync(TValue currentItem, int currentRowIndex, int currentCellIndex, bool beginEdit)
    {
        if (!AddNewRowOnLastCellExit
            || EditSettingsRef?.AllowAdding != true
            || DataSource is not IList<TValue>)
            return false;

        if (!IsLastKeyboardNavigationCell(currentItem, currentRowIndex, currentCellIndex))
            return false;

        if (CanAddNewRowOnLastCellExit?.Invoke(currentItem) == false)
            return false;

        var row = CreateNewItem();
        if (row is null)
            return false;

        ClearTrailingNewRowMarker();
        if (!beginEdit)
            PreserveRowWindowOnNextListChange(row);
        await AppendRowAsync(row, beginEdit: beginEdit);
        TrackTrailingNewRow(row);
        SyncDataSourceChangeTrackers();
        return true;
    }

    private bool IsLastKeyboardNavigationCell(TValue currentItem, int currentRowIndex, int currentCellIndex)
    {
        var columns = VisibleColumns.ToList();
        var rows = GetKeyboardNavigationRowItems();
        if (columns.Count == 0 || rows.Count == 0)
            return false;

        var displayRowIndex = rows.FindIndex(item =>
            EqualityComparer<TValue>.Default.Equals(item, currentItem));
        if (displayRowIndex < 0)
        {
            var resolvedItem = GetItemAtResolvedRowIndex(currentRowIndex);
            displayRowIndex = rows.FindIndex(item =>
                EqualityComparer<TValue>.Default.Equals(item, resolvedItem));
        }

        if (displayRowIndex != rows.Count - 1)
            return false;

        var cellIndex = Math.Clamp(currentCellIndex, 0, columns.Count - 1);
        if (!IsKeyboardNavigationTargetColumn(columns[cellIndex]))
            return false;

        for (var i = cellIndex + 1; i < columns.Count; i++)
        {
            if (IsKeyboardNavigationTargetColumn(columns[i]))
                return false;
        }

        return true;
    }

    private async Task<bool> TryActivateKeyboardEditTargetAsync(
        TValue item,
        int rowIndex,
        int cellIndex,
        GridColumn column,
        bool scrollIntoView = false,
        bool allowSelectionOnly = false,
        bool requestRender = true)
    {
        if (string.IsNullOrWhiteSpace(column.Field) || !IsCellSelectable(item, column))
            return false;

        // A keyboard move must save the current editor against its original
        // row before selecting the destination row. If selection changes first,
        // CommitBatchEdit can mistake the destination row for a multi-edit
        // target and copy the old cell value into it.
        var committedEditor = _batchEditItem != null;
        if (committedEditor)
        {
            if (!await CommitBatchEdit())
                return false;
        }

        if (IsPagingActive && _pageState.PageSize > 0)
        {
            var displayRowIndex = SortedData.ToList().FindIndex(candidate =>
                EqualityComparer<TValue>.Default.Equals(candidate, item));
            if (displayRowIndex >= 0)
            {
                var targetPage = (displayRowIndex / _pageState.PageSize) + 1;
                if (targetPage != _pageState.CurrentPage)
                    await GoToPage(targetPage);
            }
        }

        await SelectProgrammaticCellAsync(item, column.Field);
        RememberKeyboardNavigationSource(item, rowIndex, cellIndex);
        await TryAppendTrailingNewRowFromLastCellAsync(item, rowIndex, cellIndex, beginEdit: false);
        _pendingActiveCellScrollIntoView = scrollIntoView || allowSelectionOnly;

        if (allowSelectionOnly)
        {
            // The keydown that reached this path proves focus already sits in
            // the grid host subtree; re-focusing costs a JS interop round trip
            // per keypress. Only needed when committing the editor just tore
            // down the focused input.
            if (committedEditor)
                await FocusGridHostAsync();
            // Keyboard navigation passes requestRender:false — the keydown
            // handler's implicit render already covers the active-cell move;
            // an extra explicit render doubles the wire batches per keypress
            // (each batch is a full round trip on slow connections).
            if (requestRender)
                await InvokeAsync(StateHasChanged);
            return true;
        }

        if (!IsKeyboardEditTargetColumn(column))
        {
            return false;
        }

        if (CanStartKeyboardBatchEdit(column))
        {
            var started = await TryStartBatchEdit(item, rowIndex, column);
            if (!started)
                return false;

            _pendingBatchEditScrollIntoView = scrollIntoView;
            SyncDataSourceChangeTrackers();
            if (requestRender)
                await InvokeAsync(StateHasChanged);
            return true;
        }

        await FocusGridHostAsync();
        if (requestRender)
            await InvokeAsync(StateHasChanged);
        return true;
    }

    private bool IsKeyboardNavigationTargetColumn(GridColumn column)
    {
        // Read-only/primary-key columns remain navigable; edit-entry guards
        // separately prevent them from being changed.
        return column.Visible && !string.IsNullOrWhiteSpace(column.Field);
    }

    private bool IsKeyboardEditTargetColumn(GridColumn column)
    {
        return column.Visible
            && !column.IsPrimaryKey
            && !string.IsNullOrWhiteSpace(column.Field)
            && (CanStartKeyboardBatchEdit(column)
                || CanToggleCheckboxColumn(column)
                || column.ShowEditButton
                || column.AllowCellDragSelection
                || column.EffectiveTemplate != null
                || column.Commands is { Count: > 0 });
    }

    private bool CanStartKeyboardBatchEdit(GridColumn column)
    {
        return EditSettingsRef?.AllowEditing == true
            && EditSettingsRef.Mode == EditMode.Batch
            && column.AllowEditing
            && !column.IsPrimaryKey
            && column.Type != ColumnType.CheckBox
            && column.EditTemplate == null
            && column.Commands == null
            && !string.IsNullOrWhiteSpace(column.Field);
    }

    private bool CanShowEditableCellCue(GridColumn column)
    {
        return EditSettingsRef?.AllowEditing == true
            && column.AllowEditing
            && !column.IsPrimaryKey
            && !string.IsNullOrWhiteSpace(column.Field);
    }

    private bool TryGetHorizontalKeyboardNavigation(
        KeyboardEventArgs e,
        out bool backwards,
        out bool allowRowWrap)
    {
        backwards = false;
        allowRowWrap = false;
        if (e.AltKey || e.CtrlKey || e.MetaKey)
            return false;

        if (e.Key == "Tab")
        {
            if (TabNavigationMode == GridTabNavigationMode.PageControl)
                return false;
            backwards = e.ShiftKey;
            allowRowWrap = true;
            return true;
        }

        if (e.ShiftKey)
            return false;

        if (e.Key == "ArrowLeft")
        {
            backwards = true;
            return true;
        }

        if (e.Key == "ArrowRight")
        {
            backwards = false;
            return true;
        }

        return false;
    }

    private static bool IsNativeEditorCaretNavigationKey(KeyboardEventArgs e)
    {
        if (e.AltKey || e.CtrlKey || e.MetaKey || e.ShiftKey)
            return false;

        return e.Key is "ArrowLeft" or "ArrowRight";
    }

    private bool BatchEditorOwnsHorizontalArrowKeys(object? item, string? field)
    {
        var column = ResolveBatchEditColumn(field);
        if (column == null)
            return true;

        // Text/date inputs and editable combos own Left/Right for caret movement.
        // A non-editable option list has no caret: while it is CLOSED the arrows
        // belong to GridControl's browse-mode cell navigation.
        return column.AllowCustomEditOptionValue || !HasEditOptions(column, item);
    }

    private async Task<bool> ShouldNavigateOutOfBatchEditorOnHorizontalArrowAsync(KeyboardEventArgs e)
    {
        if (e.Key is not ("ArrowLeft" or "ArrowRight"))
            return false;

        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            return await _gridJsModule.InvokeAsync<bool>(
                "isInputCaretAtHorizontalBoundary",
                _batchEditInputRef,
                e.Key);
        }
        catch
        {
            // Without caret-position support, keep native text-editor behavior.
            return false;
        }
    }

    private bool IsCursorSeedingNavigationKey(KeyboardEventArgs e) =>
        TryGetHorizontalKeyboardNavigation(e, out _, out _)
        || TryGetVerticalKeyboardNavigation(e, out _)
        || TryGetScrollKeyboardNavigation(e, out _);

    private static bool TryGetVerticalKeyboardNavigation(KeyboardEventArgs e, out int rowDelta)
    {
        rowDelta = 0;
        if (e.AltKey || e.CtrlKey || e.MetaKey || e.ShiftKey)
            return false;

        if (e.Key == "ArrowUp")
        {
            rowDelta = -1;
            return true;
        }

        if (e.Key == "ArrowDown")
        {
            rowDelta = 1;
            return true;
        }

        return false;
    }

    private static bool TryGetScrollKeyboardNavigation(KeyboardEventArgs e, out GridScrollNavigationKey key)
    {
        key = GridScrollNavigationKey.PageDown;
        if (e.AltKey || e.ShiftKey)
            return false;

        if (!e.CtrlKey && !e.MetaKey)
        {
            if (e.Key == "PageUp")
            {
                key = GridScrollNavigationKey.PageUp;
                return true;
            }

            if (e.Key == "PageDown")
            {
                key = GridScrollNavigationKey.PageDown;
                return true;
            }

            return false;
        }

        if (e.Key == "Home")
        {
            key = GridScrollNavigationKey.Home;
            return true;
        }

        if (e.Key == "End")
        {
            key = GridScrollNavigationKey.End;
            return true;
        }

        return false;
    }

    private static bool TryGetShiftArrowSelection(KeyboardEventArgs e, out int rowDelta, out int cellDelta)
    {
        rowDelta = 0;
        cellDelta = 0;
        if (!e.ShiftKey || e.AltKey || e.CtrlKey || e.MetaKey)
            return false;

        switch (e.Key)
        {
            case "ArrowUp":
                rowDelta = -1;
                return true;
            case "ArrowDown":
                rowDelta = 1;
                return true;
            case "ArrowLeft":
                cellDelta = -1;
                return true;
            case "ArrowRight":
                cellDelta = 1;
                return true;
            default:
                return false;
        }
    }

    private int ResolveVisibleColumnIndex(string? field)
    {
        if (string.IsNullOrWhiteSpace(field))
            return -1;

        var columns = VisibleColumns.ToList();
        return columns.FindIndex(column =>
            string.Equals(column.Field, field, StringComparison.OrdinalIgnoreCase));
    }

    private bool IsBatchEditing(TValue item, string field)
    {
        if (_batchEditItem == null || _batchEditField != field) return false;
        return EqualityComparer<TValue>.Default.Equals(_batchEditItem, item);
    }

    private string? ResolveTypeAheadTargetField()
    {
        return ResolveTypeAheadTargetColumn()?.Field;
    }

    private GridColumn? ResolveTypeAheadTargetColumn()
    {
        if (BatchEditBehavior == GridBatchEditBehavior.SingleCell && _activeCell.HasValue)
        {
            var activeCol = VisibleColumns.ElementAtOrDefault(_activeCell.Value.CellIndex);
            if (CanReceiveTypeAhead(activeCol))
                return activeCol;
        }

        if (_rowSelectionTypeAheadTargetCaptured)
        {
            if (string.IsNullOrWhiteSpace(_rowSelectionTypeAheadTargetField))
                return null;

            return FindTypeAheadColumnByField(_rowSelectionTypeAheadTargetField);
        }

        var fallbackField = !string.IsNullOrWhiteSpace(TypeAheadTargetField)
            ? TypeAheadTargetField
            : TypeAheadFallbackField;
        if (!string.IsNullOrWhiteSpace(fallbackField))
        {
            var configured = VisibleColumns.FirstOrDefault(c =>
                string.Equals(c.Field, fallbackField, StringComparison.OrdinalIgnoreCase));
            if (CanReceiveTypeAhead(configured))
                return configured;
        }

        if (_activeCell.HasValue)
        {
            var col = VisibleColumns.ElementAtOrDefault(_activeCell.Value.CellIndex);
            if (CanReceiveTypeAhead(col))
                return col;
        }

        return null;
    }

    private GridColumn? FindTypeAheadColumnByField(string field)
    {
        var col = VisibleColumns.FirstOrDefault(c =>
            string.Equals(c.Field, field, StringComparison.OrdinalIgnoreCase));
        return CanReceiveTypeAhead(col) ? col : null;
    }

    private bool IsTypeAheadPreviewCell(TValue item, GridColumn col)
    {
        if (_typeAheadBuffer.Length == 0) return false;
        if (string.IsNullOrWhiteSpace(col.Field)) return false;
        if (!IsCellEditableForItem(item, col)) return false;

        var target = ResolveTypeAheadTargetField();
        if (string.IsNullOrWhiteSpace(target)
            || !string.Equals(col.Field, target, StringComparison.OrdinalIgnoreCase))
            return false;

        if (BatchEditBehavior == GridBatchEditBehavior.SingleCell)
            return IsSingleCellColumnMassEditPreviewCell(item, col)
                || IsActiveCell(item, col.Field);

        return _selectedItems.Contains(item);
    }

    private bool IsActiveCell(TValue item, string field)
    {
        if (!_activeCell.HasValue) return false;
        var col = VisibleColumns.ElementAtOrDefault(_activeCell.Value.CellIndex);
        if (col == null || !string.Equals(col.Field, field, StringComparison.OrdinalIgnoreCase))
            return false;

        var activeItem = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
        return activeItem != null && EqualityComparer<TValue>.Default.Equals(activeItem, item);
    }

    private bool IsSingleCellColumnMassEditPreviewCell(TValue item, GridColumn col)
    {
        if (!SingleCellColumnMassEditEnabled || !_activeCell.HasValue)
            return false;

        var activeColumnIndex = _activeCell.Value.CellIndex;
        var activeCol = VisibleColumns.ElementAtOrDefault(activeColumnIndex);
        if (activeCol == null
            || string.IsNullOrWhiteSpace(activeCol.Field)
            || !string.Equals(activeCol.Field, col.Field, StringComparison.OrdinalIgnoreCase))
            return false;

        var rowIndex = ResolveRowIndex(item, -1);
        return rowIndex >= 0 && _selectedCells.Contains((rowIndex, activeColumnIndex));
    }

    // ── Toolbar ──────────────────────────────────────────────────────────

    private async Task OnToolbarClick(string item)
    {
        LogGridAction("ToolbarClicked", item);
        switch (item.ToLower())
        {
            case "add":
                StartAdd();
                break;
            case "edit":
                if (_selectedItems.Count == 1)
                {
                    var sel = _selectedItems.First();
                    var idx = PagedData.ToList().IndexOf(sel);
                    await StartEdit(sel, idx);
                }
                break;
            case "delete":
                if (_selectedItems.Count > 0)
                {
                    await RequestRowDeletionAsync(_selectedItems
                        .Select(sel => (sel, ResolveRowIndex(sel, -1))).ToArray());
                }
                break;
            case "csv":
                await ExportToCsvAsync();
                break;
            case "excel":
                await ExportToXlsxAsync();
                break;
            case "pdf":
                await ExportToPdfAsync();
                break;
        }

        if (OnToolbarItemClick.HasDelegate)
            await OnToolbarItemClick.InvokeAsync(item);
    }

    // ── Keyboard Navigation ──────────────────────────────────────────────

    private async Task HandleKeyDown(KeyboardEventArgs e)
    {
        // One-shot from the editor's Enter commit: swallow the bubbled leg of
        // that same keypress entirely (row-commit, EditOnEnterKey, navigation).
        // Any other key clears the flag — it can only ever apply to the very
        // next host-observed key, which IS the bubbled Enter.
        var suppressEnterReopen = _suppressNextHostEnterEditOpen
            && (e.Key == "Enter" || e.Key == "NumpadEnter");
        _suppressNextHostEnterEditOpen = false;
        // A key reaching the grid comes after any header press's own focus event, so
        // a guard left by a press released outside the grid is stale.
        _headerPointerFocusPending = false;
        if (_activeCell.HasValue)
            _headerSeedField = null;
        if (suppressEnterReopen)
            return;

        if (await TryHandleCustomKeyboardShortcutAsync(e))
            return;

        // While the batch editor owns the keyboard (mounted, focus applied),
        // plain typing keys bubbling up from its input need no grid work.
        if (_batchEditItem != null
            && !_pendingBatchEditFocus
            && !_batchEditHostKeyHandoffOpen
            && IsEditorOwnedTypingKey(e))
        {
            _suppressNextRenderOnce = true;
            return;
        }

        // Left/Right belong to a text caret while a text-capable editor is open.
        // A closed, non-editable option-list button has no caret and must keep
        // grid browse-mode navigation. The editor's own handler already declines
        // to navigate text keys, but the same keydown can also reach this host.
        if (_batchEditItem != null
            && BatchEditorOwnsHorizontalArrowKeys(_batchEditItem, _batchEditField)
            && IsNativeEditorCaretNavigationKey(e))
            return;

        // A key that belongs to an open or pending batch editor — Enter, and the
        // typing keys the editor owns (characters, Backspace, Delete) — never goes
        // to the page's host-key callback. The ServerBacked one-shot above covers
        // the commit-then-bubble interleave, but on a ClientBuffered grid nothing
        // arms it, and in the attach gap / single-click+type pending window the
        // editor's JS stopPropagation isn't in place yet — so one physical Enter
        // both committed the buffered text AND fired the host action (e.g.
        // FInboxCustomQuote: Enter = BuildQuote, so the modal popped over the
        // commit), and one Delete typed into the not-yet-focused editor would also
        // run the host's own Delete. Only the callback is skipped: the
        // pending-commit and dropdown handoff paths below still receive the key
        // unchanged.
        var editorOwnsHostKey = (_batchEditItem != null || _pendingBatchEditFocus || _batchEditHostKeyHandoffOpen)
            && (e.Key is "Enter" or "NumpadEnter" || IsEditorOwnedTypingKey(e));

        if (!editorOwnsHostKey && EventsRef?.OnHostKeyDown.HasDelegate == true)
            await EventsRef.OnHostKeyDown.InvokeAsync(e);

        if (await TryHandleCellContextShortcutAsync(e))
            return;

        if (await TryHandleRowSelectionCellKeyAsync(e))
            return;

        if (await TryApplyKeyToPendingBatchEditorAsync(e))
            return;

        if (await TryApplyKeyToActiveBatchDropdownAsync(e))
            return;

        if (e.Key == "Escape" && _isEditing)
        {
            CancelEdit();
            return;
        }

        // Host-level Escape for an open BATCH edit. Normally the editor's own
        // keydown handles Escape, but when its commit keeps failing list
        // validation the DOM focus can end up on the host (click-away, focus
        // races) — without this branch Escape was a dead key and the invalid
        // editor could not be dismissed at all (every click elsewhere re-failed
        // the commit and bailed).
        if (e.Key == "Escape" && _batchEditItem != null)
        {
            await CancelActiveBatchEditAsync();
            return;
        }

        if (BatchEditBehavior == GridBatchEditBehavior.SingleCell
            && _batchEditItem == null
            && _typeAheadBuffer.Length > 0
            && e.Key == "Escape")
        {
            await CancelPendingTypeAheadAndClearSelectionAsync();
            return;
        }

        if (e.Key == "F2" && !e.CtrlKey && !e.AltKey && !e.MetaKey)
        {
            if (!_isEditing && _batchEditItem == null && EditSettingsRef?.AllowEditing == true)
            {
                if (EditSettingsRef.Mode == EditMode.Batch)
                {
                    if (TryGetActiveKeyboardBatchEditCell(out var f2Item, out var f2Row, out var f2Column))
                        await TryStartBatchEdit(f2Item, f2Row, f2Column, selectAllOnStart: true);
                }
                else if (_selectedItems.Count == 1)
                {
                    var selected = _selectedItems.First();
                    await StartEdit(selected, ResolveRowIndex(selected, -1));
                }
            }
            return;
        }

        if (await TryInvokeActiveEditButtonAsync(e) || await TryOpenActiveDropDownAsync(e))
            return;

        if ((e.Key is " " or "Spacebar" or "Enter" or "NumpadEnter")
            && await TryToggleActiveCheckboxAsync())
        {
            return;
        }

        if ((e.Key == "Enter" || e.Key == "NumpadEnter") && await TryFillSelectedCellsFromActiveCellAsync(e))
            return;

        if (BatchEditBehavior == GridBatchEditBehavior.SingleCell
            && _batchEditItem == null
            && _typeAheadBuffer.Length > 0
            && (e.Key == "Enter" || e.Key == "NumpadEnter"))
        {
            await CommitPendingSingleCellTypeAheadAsync(collapseSelectionToAnchor: true);
            return;
        }

        if ((e.Key == "Enter" || e.Key == "NumpadEnter") && await TryCommitSelectedRowOnEnterAsync(e))
            return;

        if (_batchEditItem == null
            && _typeAheadBuffer.Length > 0
            && HasRowSelectionTypeAheadSelection()
            && IsRowSelectionTypeAheadCommitKey(e, out var commitAndStop))
        {
            var committed = await CommitPendingRowSelectionTypeAheadAsync();
            if (committed && commitAndStop)
                return;
        }

        if (await TryActivateActiveCellTemplatePopupAsync(e))
            return;

        // VB6 flexEDKbdMouse: Enter opens the in-cell editor on the active
        // editable cell instead of falling through to navigation.
        if ((e.Key == "Enter" || e.Key == "NumpadEnter")
            && EditSettingsRef?.EditOnEnterKey == true
            && _batchEditItem == null
            && TryGetActiveKeyboardBatchEditCell(out var enterItem, out var enterRowIndex, out var enterCol)
            && !HasEditOptions(enterCol, enterItem))
        {
            if (await TryStartBatchEdit(enterItem, enterRowIndex, enterCol, selectAllOnStart: true))
            {
                await InvokeAsync(StateHasChanged);
                return;
            }
        }

        if (_headerSeedField != null
            && !IsItemsProviderLoading
            && _batchEditItem == null
            && !_isEditing
            && !_activeCell.HasValue
            && SeedActiveCellOnHostFocus
            && !_hasLastKeyboardNavigationSource
            && IsCursorSeedingNavigationKey(e)
            && !TryResolveSelectedRowNavigationSource(false, out _, out _, out _))
        {
            // A header press focuses the grid without a cursor; the first
            // navigation key seeds it (on the header's column) and then moves from it.
            // Not while a sort's provider reload is fetching: the rows are outgoing.
            TrySeedKeyboardActiveCell();
        }

        if (_batchEditItem == null && await TryExtendSelectionWithShiftArrowAsync(e))
            return;

        if ((!e.ShiftKey || e.Key == "Tab") && !ShouldPreserveKeyboardRangeAnchorForRowTypeAhead(e))
            ClearKeyboardRangeSelectionAnchor();

        if (TryGetHorizontalKeyboardNavigation(e, out var backwards, out var allowRowWrap))
        {
            if (BatchEditBehavior == GridBatchEditBehavior.SingleCell
                && _batchEditItem == null
                && _typeAheadBuffer.Length > 0)
            {
                await CommitPendingSingleCellTypeAheadAsync();
            }

            if (await NavigateFromActiveCellAsync(backwards, allowRowWrap))
                return;
        }

        if (TryGetVerticalKeyboardNavigation(e, out var rowDelta))
        {
            if (BatchEditBehavior == GridBatchEditBehavior.SingleCell
                && _batchEditItem == null
                && _typeAheadBuffer.Length > 0)
            {
                await CommitPendingSingleCellTypeAheadAsync();
            }

            if (await NavigateVerticallyFromActiveCellAsync(rowDelta))
                return;
        }

        if (TryGetScrollKeyboardNavigation(e, out var scrollKey))
        {
            if (BatchEditBehavior == GridBatchEditBehavior.SingleCell
                && _batchEditItem == null
                && _typeAheadBuffer.Length > 0)
            {
                await CommitPendingSingleCellTypeAheadAsync();
            }

            if (await NavigateByScrollKeyFromActiveCellAsync(scrollKey))
                return;
        }

        if (BatchEditBehavior == GridBatchEditBehavior.SingleCell
            && _batchEditItem == null
            && await HandleSingleCellTypeAheadKeyAsync(e))
            return;

        // Type-ahead: when multiple rows are selected and no batch edit is active,
        // let user type a value and press Enter to apply it to the captured column.
        if (HasRowSelectionTypeAheadSelection() && _batchEditItem == null)
        {
            var targetCol = ResolveTypeAheadTargetColumn();
            if (e.Key is { Length: 1 })
            {
                if (targetCol == null || !IsEditableTypeAheadKey(e, targetCol)
                    || !_selectedItems.Any(item => IsCellEditableForItem(item, targetCol)))
                    return;

                // Prevent multiple decimal points
                if (targetCol.Type == ColumnType.Number
                    && e.Key == "."
                    && _typeAheadBuffer.Contains('.'))
                    return;

                _typeAheadBuffer += e.Key;
                await NotifyTypeAheadChangedAsync();
                return;
            }

            if (e.Key == "Backspace" && _typeAheadBuffer.Length > 0)
            {
                _typeAheadBuffer = _typeAheadBuffer[..^1];
                await NotifyTypeAheadChangedAsync();
                return;
            }

            if (e.Key == "Escape" && _typeAheadBuffer.Length > 0)
            {
                await CancelPendingTypeAheadAndClearSelectionAsync();
                return;
            }
        }

        if (_batchEditItem == null && await TryStartActiveBatchEditFromTypedKeyAsync(e))
            return;

        if (_batchEditItem == null && !_isEditing && await HandleTypeSearchKeyAsync(e))
            return;

        if (EnableTypeSearch && _typeSearchBuffer.Length > 0)
            ClearTypeSearchBuffer();
    }

    private async Task<bool> TryApplyKeyToPendingBatchEditorAsync(KeyboardEventArgs e)
    {
        if (_batchEditItem == null || string.IsNullOrWhiteSpace(_batchEditField))
            return false;
        if (!_pendingBatchEditFocus && !_batchEditHostKeyHandoffOpen)
            return false;
        if (e.AltKey || e.CtrlKey || e.MetaKey)
            return false;

        var col = ResolveBatchEditColumn(_batchEditField);
        if (col == null || HasEditOptions(col, _batchEditItem) || col.Type == ColumnType.CheckBox)
            return false;

        if (e.Key == "Backspace")
        {
            var current = _batchEditValue ?? string.Empty;
            if (current.Length == 0)
                return true;

            UpdateBatchEditValue(_batchEditItem, _batchEditField, current[..^1]);
            await PushBatchEditorDomValueAsync();
            await InvokeAsync(StateHasChanged);
            return true;
        }

        if (!IsEditableTypeAheadKey(e, col))
            return false;

        var nextValue = _pendingBatchEditSelectAll && !_batchEditDirty
            ? e.Key
            : (_batchEditValue ?? string.Empty) + e.Key;
        _pendingBatchEditSelectAll = false;
        UpdateBatchEditValue(_batchEditItem, _batchEditField, nextValue);
        await PushBatchEditorDomValueAsync();
        await InvokeAsync(StateHasChanged);
        return true;
    }

    private async Task<bool> HandleTypeSearchKeyAsync(KeyboardEventArgs e)
    {
        if (!EnableTypeSearch)
            return false;
        if (e.AltKey || e.CtrlKey || e.MetaKey)
            return false;

        if (e.Key == "Escape" && _typeSearchBuffer.Length > 0)
        {
            ClearTypeSearchBuffer();
            await InvokeAsync(StateHasChanged);
            return true;
        }

        if (e.Key == "Backspace" && _typeSearchBuffer.Length > 0)
        {
            _typeSearchBuffer = _typeSearchBuffer[..^1];
            await MoveTypeSearchSelectionAsync();
            return true;
        }

        if (!IsTypeSearchCharacterKey(e))
            return false;

        var now = DateTime.UtcNow;
        var delay = Math.Max(1, TypeSearchDelaySeconds);
        if (_typeSearchBuffer.Length > 0
            && (now - _typeSearchLastInputUtc).TotalSeconds > delay)
        {
            ClearTypeSearchBuffer();
        }

        _typeSearchLastInputUtc = now;
        _typeSearchBuffer += e.Key;
        await MoveTypeSearchSelectionAsync();
        return true;
    }

    private static bool IsTypeSearchCharacterKey(KeyboardEventArgs e)
    {
        return e.Key is { Length: 1 } && !char.IsControl(e.Key[0]);
    }

    private async Task MoveTypeSearchSelectionAsync()
    {
        _typeSearchLastInputUtc = DateTime.UtcNow;

        if (_typeSearchBuffer.Length == 0)
        {
            ClearTypeSearchBuffer();
            await InvokeAsync(StateHasChanged);
            return;
        }

        var columns = VisibleColumns.ToList();
        if (columns.Count == 0)
            return;

        var targetColumnIndex = ResolveTypeSearchColumnIndex(columns);
        if (targetColumnIndex < 0 || targetColumnIndex >= columns.Count)
            return;

        var targetColumn = columns[targetColumnIndex];
        if (string.IsNullOrWhiteSpace(targetColumn.Field))
            return;

        var rows = SortedData.ToList();
        _pageState.TotalRecords = rows.Count;
        EnsureCurrentPageInRange();

        var matchDisplayIndex = rows.FindIndex(item =>
            IsCellSelectable(item, targetColumn) && GetCellDisplayValue(item, targetColumn)
                .StartsWith(_typeSearchBuffer, StringComparison.CurrentCultureIgnoreCase));

        if (matchDisplayIndex < 0)
        {
            _hasTypeSearchMatch = false;
            _typeSearchMatchItem = default;
            _typeSearchMatchField = null;
            await InvokeAsync(StateHasChanged);
            return;
        }

        var matchItem = rows[matchDisplayIndex];
        if (IsPagingActive && _pageState.PageSize > 0)
        {
            var targetPage = (matchDisplayIndex / _pageState.PageSize) + 1;
            if (targetPage != _pageState.CurrentPage)
                await GoToPage(targetPage);
        }

        var resolvedRowIndex = ResolveRowIndex(matchItem, matchDisplayIndex);
        _selectedItems.Clear();
        if (AllowSelection && SelectionSettingsRef?.Mode != SelectionMode.Cell)
            _selectedItems.Add(matchItem);
        _selectedCells.Clear();
        if (AllowSelection && SelectionSettingsRef?.Mode == SelectionMode.Cell)
            _selectedCells.Add((resolvedRowIndex, targetColumnIndex));

        SetActiveCell(resolvedRowIndex, targetColumnIndex);
        RememberKeyboardNavigationSource(matchItem, resolvedRowIndex, targetColumnIndex);
        _lastSelectedCell = (resolvedRowIndex, targetColumnIndex);
        _lastSelectedItem = matchItem;
        _lastSelectedRowIndex = resolvedRowIndex;
        _typeSearchMatchItem = matchItem;
        _typeSearchMatchField = targetColumn.Field;
        _hasTypeSearchMatch = true;
        _pendingActiveCellScrollIntoView = true;

        // A cursor-only grid (AllowSelection=false) only moves the active cell.
        if (AllowSelection)
        {
            if (EventsRef?.RowSelected.HasDelegate == true)
                await EventsRef.RowSelected.InvokeAsync(new RowSelectEventArgs<TValue> { Data = matchItem, RowIndex = resolvedRowIndex });

            if (EventsRef?.CellSelected.HasDelegate == true)
            {
                await EventsRef.CellSelected.InvokeAsync(new CellSelectEventArgs<TValue>
                {
                    Data = matchItem,
                    RowIndex = resolvedRowIndex,
                    CellIndex = targetColumnIndex,
                    CurrentValue = GetPropertyValue(matchItem, targetColumn.Field)
                });
            }

            await NotifySelectionChangedAsync(GridSelectionChangeSource.Keyboard);
        }
        await FocusGridHostAsync();
        await InvokeAsync(StateHasChanged);
    }

    private int ResolveTypeSearchColumnIndex(IReadOnlyList<GridColumn> columns)
    {
        // Header-clicked/sorted column wins until a later cell click retargets
        // (owner directive 2026-08-01: type-over search follows the column
        // whose header was clicked).
        if (!string.IsNullOrWhiteSpace(_typeSearchHeaderField))
        {
            for (var i = 0; i < columns.Count; i++)
            {
                if (string.Equals(columns[i].Field, _typeSearchHeaderField, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            _typeSearchHeaderField = null; // column hidden/removed — fall through
        }

        if (_activeCell.HasValue
            && _activeCell.Value.CellIndex >= 0
            && _activeCell.Value.CellIndex < columns.Count
            && !string.IsNullOrWhiteSpace(columns[_activeCell.Value.CellIndex].Field))
        {
            return _activeCell.Value.CellIndex;
        }

        if (_lastSelectedCell.HasValue
            && _lastSelectedCell.Value.CellIndex >= 0
            && _lastSelectedCell.Value.CellIndex < columns.Count
            && !string.IsNullOrWhiteSpace(columns[_lastSelectedCell.Value.CellIndex].Field))
        {
            return _lastSelectedCell.Value.CellIndex;
        }

        for (var i = 0; i < columns.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(columns[i].Field))
                return i;
        }

        return -1;
    }

    private void ClearTypeSearchBuffer()
    {
        _typeSearchBuffer = "";
        _typeSearchLastInputUtc = DateTime.MinValue;
        _typeSearchMatchItem = default;
        _typeSearchMatchField = null;
        _hasTypeSearchMatch = false;
    }

    private bool ShouldPreserveKeyboardRangeAnchorForRowTypeAhead(KeyboardEventArgs e)
    {
        if (_batchEditItem != null || !HasRowSelectionTypeAheadSelection())
            return false;

        return e.Key is { Length: 1 }
            || e.Key == "Backspace"
            || (e.Key is "Enter" or "NumpadEnter" && _typeAheadBuffer.Length > 0)
            || (_typeAheadBuffer.Length > 0 && IsRowSelectionTypeAheadCommitKey(e, out _));
    }

    private bool IsRowSelectionTypeAheadCommitKey(KeyboardEventArgs e, out bool stopAfterCommit)
    {
        stopAfterCommit = false;

        if (e.Key is "Enter" or "NumpadEnter")
        {
            stopAfterCommit = true;
            return true;
        }

        if (TryGetHorizontalKeyboardNavigation(e, out _, out _)
            || TryGetVerticalKeyboardNavigation(e, out _)
            || TryGetShiftArrowSelection(e, out _, out _))
        {
            return true;
        }

        return false;
    }

    private async Task<bool> CommitPendingRowSelectionTypeAheadAsync(bool collapseSelection = true)
    {
        if (_typeAheadBuffer.Length == 0 || !HasRowSelectionTypeAheadSelection())
            return false;

        var targetCol = ResolveTypeAheadTargetColumn();
        if (targetCol == null)
        {
            ClearTypeAheadBuffer();
            return false;
        }

        var anchor = CaptureTypeAheadRestoreAnchor(targetCol);
        var value = _typeAheadBuffer;
        var selectedItems = _selectedItems.ToList();

        var validationItem = anchor.Item ?? selectedItems.FirstOrDefault();
        if (validationItem != null)
        {
            if (!TryResolveRequiredEditValue(targetCol, validationItem, value, out var taResolved, out var taMessage))
            {
                _typeAheadBuffer = "";
                await NotifyTypeAheadChangedAsync();

                var taRowIndex = ResolveRowIndex(validationItem, anchor.RowIndex);
                if (await TryStartBatchEdit(validationItem, taRowIndex, targetCol, selectAllOnStart: true))
                {
                    _batchEditValue = value;
                    _batchEditDirty = true;
                    _batchEditReplaceOnFirstInput = false;
                    _validationStatusMessage = taMessage;
                    _pendingBatchEditFocus = true;
                    _pendingBatchEditSelectAll = true;
                    _pendingBatchEditClientX = null;
                }
                else
                {
                    _validationStatusMessage = taMessage;
                }

                await InvokeAsync(StateHasChanged);
                return false;
            }

            value = taResolved;
        }

        if (EventsRef?.OnTypeAheadCommit.HasDelegate == true)
        {
            var editableTargets = selectedItems.Where(i => IsCellEditableForItem(i, targetCol)).ToList();
            await EventsRef.OnTypeAheadCommit.InvokeAsync(new TypeAheadCommitArgs<TValue>
            {
                SelectedItems = editableTargets,
                ColumnName = targetCol.Field,
                Value = value
            });
            if (editableTargets.Count > 0)
            {
                LogGridCellSave(targetCol.Field, value, editableTargets.Count);
                if (editableTargets.Count > 1 || selectedItems.Count > 1)
                {
                    RecordGridMultiSelectEditGraph(
                        editMode: "SelectionTypeAhead",
                        field: targetCol.Field,
                        newValue: value,
                        selectedRowCount: selectedItems.Count,
                        selectedCellCount: _selectedCells.Count,
                        targetRowCount: editableTargets.Count,
                        updatedCellCount: editableTargets.Count);
                }
            }
        }
        else if (validationItem != null && EditSettingsRef?.AllowEditing == true && EditSettingsRef.Mode == EditMode.Batch)
        {
            // Use the same conversion, validation, per-row editability and save
            // pipeline as an in-cell editor when the host does not own bulk edits.
            if (!await TryStartBatchEdit(validationItem, anchor.RowIndex, targetCol))
                return false;
            _batchEditValue = value;
            _batchEditDirty = true;
            _batchEditReplaceOnFirstInput = false;
            _typeAheadBuffer = "";
            await CommitBatchEdit();
            if (_batchEditItem != null)
            {
                await NotifyTypeAheadChangedAsync();
                return false; // Validation retained the editor and its draft.
            }
        }
        else
        {
            return false;
        }

        ClearPassViewMemos();
        InvalidateBlazorServerOptimizationCaches();
        var selectionChanged = RestoreTypeAheadAnchor(anchor, collapseSelection);
        _typeAheadBuffer = "";
        await NotifyTypeAheadChangedAsync();

        await FocusGridHostAsync();
        if (selectionChanged)
            await NotifySelectionChangedAsync(GridSelectionChangeSource.Keyboard);
        await InvokeAsync(StateHasChanged);
        return true;
    }

    private async Task<bool> CommitPendingTypeAheadFromPointerAsync()
    {
        if (_batchEditItem != null || _typeAheadBuffer.Length == 0)
            return false;

        if (BatchEditBehavior == GridBatchEditBehavior.SingleCell)
        {
            return await CommitPendingSingleCellTypeAheadAsync();
        }

        return await CommitPendingRowSelectionTypeAheadAsync(collapseSelection: false);
    }

    private async Task HandleGridFocusOut(FocusEventArgs _)
    {
        if (_batchEditItem != null || _typeAheadBuffer.Length == 0)
            return;

        if (BatchEditBehavior == GridBatchEditBehavior.SingleCell)
        {
            await CommitPendingSingleCellTypeAheadAsync();
        }
        else
        {
            await CommitPendingRowSelectionTypeAheadAsync(collapseSelection: false);
        }

        _suppressNextPointerSelectionAfterTypeAheadCommit = false;
    }

    private async Task CancelPendingTypeAheadAndClearSelectionAsync()
    {
        var selectionChanged = _selectedItems.Count > 0 || _selectedCells.Count > 0;

        _typeAheadBuffer = "";
        _selectedItems.Clear();
        _selectedCells.Clear();
        _pointerFillCell = null;
        _suppressNextPointerSelectionAfterTypeAheadCommit = false;
        ClearCellDragState();
        ResetRowSelectionTypeAheadTarget();

        await NotifyTypeAheadChangedAsync();
        if (selectionChanged)
            await NotifySelectionChangedAsync(GridSelectionChangeSource.Keyboard);
        await InvokeAsync(StateHasChanged);
    }

    private TypeAheadRestoreAnchor CaptureTypeAheadRestoreAnchor(GridColumn targetCol)
    {
        var targetCellIndex = ResolveVisibleColumnIndex(targetCol.Field);
        if (targetCellIndex < 0 && _activeCell.HasValue)
            targetCellIndex = _activeCell.Value.CellIndex;
        if (targetCellIndex < 0)
            targetCellIndex = 0;

        if (_keyboardRangeAnchorItem != null)
        {
            var rowIndex = ResolveRowIndex(_keyboardRangeAnchorItem, -1);
            if (rowIndex >= 0)
                return new TypeAheadRestoreAnchor(_keyboardRangeAnchorItem, rowIndex, targetCellIndex);
        }

        if (_activeCell.HasValue)
        {
            var activeItem = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
            if (activeItem != null)
                return new TypeAheadRestoreAnchor(activeItem, ResolveRowIndex(activeItem, _activeCell.Value.RowIndex), targetCellIndex);
        }

        var selected = _lastSelectedItem != null && _selectedItems.Contains(_lastSelectedItem)
            ? _lastSelectedItem
            : _selectedItems.FirstOrDefault();
        if (selected != null)
            return new TypeAheadRestoreAnchor(selected, ResolveRowIndex(selected, _lastSelectedRowIndex ?? 0), targetCellIndex);

        return default;
    }

    private bool RestoreTypeAheadAnchor(TypeAheadRestoreAnchor anchor, bool collapseSelection = false)
    {
        if (anchor.Item == null || anchor.RowIndex < 0 || anchor.CellIndex < 0)
            return false;

        var selectionChanged = false;

        if (collapseSelection)
        {
            _isDragSelecting = false;
            _suppressNextClickAfterDragSelect = false;
            _dragAnchorRowIndex = null;
            _dragAnchorItem = default;
            ClearCellDragState();

            if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
            {
                var target = (anchor.RowIndex, anchor.CellIndex);
                selectionChanged = _selectedCells.Count != 1 || !_selectedCells.Contains(target);
                _selectedCells.Clear();
                _selectedCells.Add(target);
                _selectedItems.Clear();
            }
            else
            {
                selectionChanged = _selectedItems.Count != 1 || !_selectedItems.Contains(anchor.Item);
                _selectedItems.Clear();
                _selectedItems.Add(anchor.Item);
                _selectedCells.Clear();
            }

            ResetRowSelectionTypeAheadTarget();
        }

        SetActiveCell(anchor.RowIndex, anchor.CellIndex);
        RememberKeyboardNavigationSource(anchor.Item, anchor.RowIndex, anchor.CellIndex);
        _lastSelectedCell = (anchor.RowIndex, anchor.CellIndex);
        _lastSelectedItem = anchor.Item;
        _lastSelectedRowIndex = anchor.RowIndex;
        _pendingActiveCellScrollIntoView = true;

        return selectionChanged;
    }

    private readonly record struct TypeAheadRestoreAnchor(TValue? Item, int RowIndex, int CellIndex);

    private async Task<bool> TryStartActiveBatchEditFromTypedKeyAsync(KeyboardEventArgs e)
    {
        if (_isEditing || _batchEditItem != null)
            return false;
        if (e.AltKey || e.CtrlKey || e.MetaKey)
            return false;
        if (!TryGetActiveKeyboardBatchEditCell(out var item, out var rowIndex, out var col))
            return false;
        if (HasEditOptions(col, item))
            return false;
        if (!IsEditableTypeAheadKey(e, col))
            return false;

        ClearKeyboardRangeSelectionAnchor();
        var started = await TryStartBatchEdit(item, rowIndex, col);
        if (!started || !IsActiveBatchEditSource(item, col.Field))
            return false;

        _batchEditValue = ApplyColumnMaxLength(e.Key, col);
        _batchEditDirty = true;
        _batchEditReplaceOnFirstInput = false;
        _pendingBatchEditSelectAll = false;
        _pendingBatchEditClientX = null;
        await InvokeAsync(StateHasChanged);
        return true;
    }

    private bool TryGetActiveKeyboardBatchEditCell(out TValue item, out int rowIndex, out GridColumn col)
    {
        item = default!;
        rowIndex = -1;
        col = default!;

        if (!_activeCell.HasValue)
            return false;

        var candidateCol = VisibleColumns.ElementAtOrDefault(_activeCell.Value.CellIndex);
        if (candidateCol == null || !CanStartKeyboardBatchEdit(candidateCol))
            return false;

        var candidateItem = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
        if (candidateItem == null)
            return false;

        item = candidateItem;
        rowIndex = ResolveRowIndex(candidateItem, _activeCell.Value.RowIndex);
        col = candidateCol;
        return true;
    }

    private async Task<bool> TryExtendSelectionWithShiftArrowAsync(KeyboardEventArgs e)
    {
        if (!TryGetShiftArrowSelection(e, out var rowDelta, out var cellDelta))
            return false;
        if (!AllowSelection || _isEditing || _batchEditItem != null)
            return false;
        if ((SelectionSettingsRef?.Type ?? SelectionType.Single) == SelectionType.Single
            && SelectionSettingsRef?.Mode != SelectionMode.Cell
            && SelectionSettingsRef?.ModifierKeysExtendSelection == false)
            return false;

        var rows = GetKeyboardNavigationRowItems();
        var columns = VisibleColumns.ToList();
        if (rows.Count == 0 || columns.Count == 0)
            return false;

        if (!TryResolveActiveSelectionCell(rows, columns, out var currentItem, out var currentVisibleRowIndex, out var currentCellIndex))
            return false;

        if (_keyboardRangeAnchorItem == null)
        {
            _keyboardRangeAnchorItem = currentItem;
            _keyboardRangeAnchorCellIndex = currentCellIndex;
        }

        var targetVisibleRowIndex = Math.Clamp(currentVisibleRowIndex + rowDelta, 0, rows.Count - 1);
        var targetCellIndex = Math.Clamp(currentCellIndex + cellDelta, 0, columns.Count - 1);
        while (!IsCellSelectable(rows[targetVisibleRowIndex], columns[targetCellIndex]))
        {
            var nextRow = targetVisibleRowIndex + rowDelta;
            var nextCell = targetCellIndex + cellDelta;
            if (nextRow < 0 || nextRow >= rows.Count || nextCell < 0 || nextCell >= columns.Count)
                return true;
            targetVisibleRowIndex = nextRow;
            targetCellIndex = nextCell;
        }
        var targetItem = rows[targetVisibleRowIndex];
        var targetResolvedRowIndex = ResolveRowIndex(targetItem, targetVisibleRowIndex);
        var anchorVisibleRowIndex = rows.IndexOf(_keyboardRangeAnchorItem);
        if (anchorVisibleRowIndex < 0)
        {
            _keyboardRangeAnchorItem = currentItem;
            _keyboardRangeAnchorCellIndex = currentCellIndex;
            anchorVisibleRowIndex = currentVisibleRowIndex;
        }

        var anchorCellIndex = Math.Clamp(_keyboardRangeAnchorCellIndex, 0, columns.Count - 1);

        var cellsBefore = SelectionSettingsRef?.Mode == SelectionMode.Cell ? _selectedCells.ToHashSet() : null;
        if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
        {
            var startRow = Math.Min(anchorVisibleRowIndex, targetVisibleRowIndex);
            var endRow = Math.Max(anchorVisibleRowIndex, targetVisibleRowIndex);
            var startCell = SingleCellColumnMassEditEnabled
                ? anchorCellIndex
                : Math.Min(anchorCellIndex, targetCellIndex);
            var endCell = SingleCellColumnMassEditEnabled
                ? anchorCellIndex
                : Math.Max(anchorCellIndex, targetCellIndex);

            _selectedCells.Clear();
            for (var r = startRow; r <= endRow; r++)
            {
                var resolvedRow = ResolveRowIndex(rows[r], r);
                for (var c = startCell; c <= endCell; c++)
                    if (IsCellSelectable(rows[r], columns[c]))
                        _selectedCells.Add((resolvedRow, c));
            }
        }
        else
        {
            var start = Math.Min(anchorVisibleRowIndex, targetVisibleRowIndex);
            var end = Math.Max(anchorVisibleRowIndex, targetVisibleRowIndex);
            _selectedItems.Clear();
            for (var i = start; i <= end; i++)
                _selectedItems.Add(rows[i]);
            ResetRowSelectionTypeAheadTarget();
            await NotifySelectionChangedAsync(GridSelectionChangeSource.Keyboard);
        }

        SetActiveCell(targetResolvedRowIndex, targetCellIndex);
        RememberKeyboardNavigationSource(targetItem, targetResolvedRowIndex, targetCellIndex);
        if (SelectionSettingsRef?.Mode != SelectionMode.Cell)
            CaptureRowSelectionTypeAheadTarget(targetCellIndex);
        _lastSelectedCell = (targetResolvedRowIndex, targetCellIndex);
        _lastSelectedItem = targetItem;
        _lastSelectedRowIndex = targetResolvedRowIndex;
        _pendingActiveCellScrollIntoView = true;
        // A changed cell range is reported once the active cell has moved. A single-cell
        // type-ahead waiting for Enter keeps its buffer, so Enter still fills the band with
        // the typed value.
        if (cellsBefore != null && !cellsBefore.SetEquals(_selectedCells))
            await NotifySelectionChangedAsync(GridSelectionChangeSource.Keyboard, keepTypeAhead: true);

        if (EventsRef?.CellSelected.HasDelegate == true)
        {
            var targetField = columns[targetCellIndex].Field;
            var value = string.IsNullOrWhiteSpace(targetField) ? null : GetPropertyValue(targetItem, targetField);
            await EventsRef.CellSelected.InvokeAsync(new CellSelectEventArgs<TValue>
            {
                Data = targetItem,
                RowIndex = targetResolvedRowIndex,
                CellIndex = targetCellIndex,
                CurrentValue = value,
                IsShiftPressed = true
            });
        }

        await FocusGridHostAsync();
        await InvokeAsync(StateHasChanged);
        return true;
    }

    private bool TryResolveActiveSelectionCell(
        List<TValue> rows,
        List<GridColumn> columns,
        out TValue item,
        out int visibleRowIndex,
        out int cellIndex)
    {
        item = default!;
        visibleRowIndex = -1;
        cellIndex = -1;

        if (_activeCell.HasValue)
        {
            var activeItem = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
            if (activeItem != null)
            {
                var activeVisibleIndex = rows.IndexOf(activeItem);
                if (activeVisibleIndex >= 0)
                {
                    item = activeItem;
                    visibleRowIndex = activeVisibleIndex;
                    cellIndex = Math.Clamp(_activeCell.Value.CellIndex, 0, columns.Count - 1);
                    return true;
                }
            }
        }

        var selectedItem = _lastSelectedItem != null && _selectedItems.Contains(_lastSelectedItem)
            ? _lastSelectedItem
            : _selectedItems.LastOrDefault();
        if (selectedItem != null)
        {
            var selectedVisibleIndex = rows.IndexOf(selectedItem);
            if (selectedVisibleIndex >= 0)
            {
                item = selectedItem;
                visibleRowIndex = selectedVisibleIndex;
                cellIndex = _lastSelectedCell?.CellIndex >= 0
                    ? Math.Clamp(_lastSelectedCell.Value.CellIndex, 0, columns.Count - 1)
                    : 0;
                return true;
            }
        }

        if (_lastSelectedCell.HasValue)
        {
            var selectedCellItem = GetItemAtResolvedRowIndex(_lastSelectedCell.Value.RowIndex);
            if (selectedCellItem != null)
            {
                var selectedCellVisibleIndex = rows.IndexOf(selectedCellItem);
                if (selectedCellVisibleIndex >= 0)
                {
                    item = selectedCellItem;
                    visibleRowIndex = selectedCellVisibleIndex;
                    cellIndex = Math.Clamp(_lastSelectedCell.Value.CellIndex, 0, columns.Count - 1);
                    return true;
                }
            }
        }

        return false;
    }

    private async Task<bool> HandleSingleCellTypeAheadKeyAsync(KeyboardEventArgs e)
    {
        if (e.AltKey || e.CtrlKey || e.MetaKey)
            return false;

        if (!HasSingleCellBulkEditSelection())
            return await TryStartActiveBatchEditFromTypedKeyAsync(e);

        if (!TryGetActiveEditableCell(out var item, out var col))
            return false;

        if ((e.Key == "Enter" || e.Key == "NumpadEnter") && _typeAheadBuffer.Length > 0)
        {
            await CommitSingleCellTypeAheadAsync(item, col);
            return true;
        }

        if (e.Key == "Escape" && _typeAheadBuffer.Length > 0)
        {
            await CancelPendingTypeAheadAndClearSelectionAsync();
            return true;
        }

        if (e.Key == "Backspace" && _typeAheadBuffer.Length > 0)
        {
            _typeAheadBuffer = _typeAheadBuffer[..^1];
            await NotifyTypeAheadChangedAsync();
            return true;
        }

        if (!IsEditableTypeAheadKey(e, col))
            return false;

        _typeAheadBuffer += e.Key;
        await NotifyTypeAheadChangedAsync();
        return true;
    }

    private bool HasSingleCellBulkEditSelection()
    {
        if (SingleCellColumnMassEditEnabled && SelectionSettingsRef?.Mode == SelectionMode.Cell)
            return _selectedCells.Count > 1;

        return _selectedItems.Count > 1;
    }

    private bool HasRowSelectionTypeAheadSelection()
    {
        return SelectionSettingsRef?.Mode != SelectionMode.Cell
            && _selectedItems.Count > 1
            && (EventsRef?.OnTypeAheadCommit.HasDelegate == true
                || (EditSettingsRef?.AllowEditing == true && EditSettingsRef.Mode == EditMode.Batch));
    }

    private async Task<bool> CommitPendingSingleCellTypeAheadAsync(bool collapseSelectionToAnchor = false)
    {
        if (_typeAheadBuffer.Length == 0)
            return false;

        if (!TryGetActiveEditableCell(out var item, out var col))
        {
            _typeAheadBuffer = "";
            await NotifyTypeAheadChangedAsync();
            await InvokeAsync(StateHasChanged);
            return false;
        }

        await CommitSingleCellTypeAheadAsync(item, col, collapseSelectionToAnchor);
        return true;
    }

    private bool TryGetActiveEditableCell(out TValue item, out GridColumn col)
    {
        item = default!;
        col = default!;

        if (!_activeCell.HasValue)
            return false;

        var candidateCol = VisibleColumns.ElementAtOrDefault(_activeCell.Value.CellIndex);
        if (candidateCol == null
            || !CanReceiveTypeAhead(candidateCol))
            return false;

        var candidateItem = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
        if (candidateItem == null || !IsCellEditableForItem(candidateItem, candidateCol))
            return false;

        item = candidateItem;
        col = candidateCol;
        return true;
    }

    private static bool IsEditableTypeAheadKey(KeyboardEventArgs e, GridColumn col)
    {
        if (e.Key is not { Length: 1 })
            return false;

        if (col.Type != ColumnType.Number)
            return true;

        return char.IsDigit(e.Key[0])
            || e.Key == "."
            || e.Key == "-"
            || e.Key == "+";
    }

    private async Task CommitSingleCellTypeAheadAsync(TValue item, GridColumn col, bool collapseSelectionToAnchor = false)
    {
        var field = col.Field;
        var newValue = _typeAheadBuffer;

        if (!TryResolveRequiredEditValue(col, item, newValue, out var scResolved, out var scMessage))
        {
            _typeAheadBuffer = "";
            await NotifyTypeAheadChangedAsync();

            var scRowIndex = ResolveRowIndex(item, _activeCell?.RowIndex ?? -1);
            if (await TryStartBatchEdit(item, scRowIndex, col, selectAllOnStart: true))
            {
                _batchEditValue = newValue;
                _batchEditDirty = true;
                _batchEditReplaceOnFirstInput = false;
                _validationStatusMessage = scMessage;
                _pendingBatchEditFocus = true;
                _pendingBatchEditSelectAll = true;
                _pendingBatchEditClientX = null;
            }
            else
            {
                _validationStatusMessage = scMessage;
            }

            await InvokeAsync(StateHasChanged);
            return;
        }

        newValue = scResolved;
        var targets = ResolveSingleCellColumnMassEditTargets(item, col);
        targets.RemoveAll(t => !IsCellEditableForItem(t, col));

        if (targets.Count > 1 && EventsRef?.OnTypeAheadCommit.HasDelegate == true)
        {
            await EventsRef.OnTypeAheadCommit.InvokeAsync(new TypeAheadCommitArgs<TValue>
            {
                SelectedItems = targets,
                ColumnName = field,
                Value = newValue
            });
        }
        else
        {
            var committedAnyCell = false;
            foreach (var target in targets)
            {
                SetPropertyValue(target, field, newValue);
                committedAnyCell = true;

                if (EventsRef?.OnCellSave.HasDelegate == true)
                {
                    await EventsRef.OnCellSave.InvokeAsync(new CellSaveArgs<TValue>
                    {
                        Data = target,
                        ColumnName = field,
                        Value = newValue
                    });
                }
            }

            if (committedAnyCell)
            {
                LogGridCellSave(field, newValue, targets.Count);
                if (targets.Count > 1)
                {
                    RecordGridMultiSelectEditGraph(
                        editMode: "CellSelectionTypeAhead",
                        field: field,
                        newValue: newValue,
                        selectedRowCount: _selectedItems.Count,
                        selectedCellCount: _selectedCells.Count,
                        targetRowCount: targets.Count,
                        updatedCellCount: targets.Count);
                }
                await EnsureTrailingNewRowIfNeededAsync();
            }
        }

        _typeAheadBuffer = "";

        // VB6 gItems: an Enter-commit of a multi-cell type-over collapses the
        // selection back to the anchor cell (where the drag started).
        if (collapseSelectionToAnchor && _selectedCells.Count > 1 && _activeCell.HasValue)
        {
            _selectedCells.Clear();
            _selectedCells.Add(_activeCell.Value);
            _lastSelectedCell = _activeCell.Value;
            await NotifySelectionChangedAsync(GridSelectionChangeSource.Programmatic);
        }

        await NotifyTypeAheadChangedAsync();
        await InvokeAsync(StateHasChanged);
    }

    private async Task<bool> TryFillSelectedCellsFromActiveCellAsync(KeyboardEventArgs e)
    {
        if (_typeAheadBuffer.Length > 0)
            return false;

        if (e.AltKey || e.CtrlKey || e.MetaKey || e.ShiftKey)
            return false;
        if (_isEditing || _batchEditItem != null)
            return false;
        if (!SingleCellColumnMassEditEnabled || SelectionSettingsRef?.Mode != SelectionMode.Cell)
            return false;
        if (_selectedCells.Count <= 1 || !_activeCell.HasValue)
            return false;

        var activeCell = _activeCell.Value;
        var col = VisibleColumns.ElementAtOrDefault(activeCell.CellIndex);
        if (col == null
            || string.IsNullOrWhiteSpace(col.Field)
            || col.IsPrimaryKey
            || (!col.AllowEditing && !col.AllowCellDragSelection))
        {
            return false;
        }

        if (_selectedCells.Any(c => c.CellIndex != activeCell.CellIndex))
            return false;

        var source = GetItemAtResolvedRowIndex(activeCell.RowIndex);
        if (source == null)
            return false;

        if (!IsCellEditableForItem(source, col))
            return false;

        var targets = ResolveSingleCellColumnMassEditTargets(source, col);
        targets.RemoveAll(t => !IsCellEditableForItem(t, col));
        if (targets.Count <= 1)
            return false;

        var sourceValue = GetPropertyValue(source, col.Field);
        if (EventsRef?.OnTypeAheadCommit.HasDelegate == true)
        {
            await EventsRef.OnTypeAheadCommit.InvokeAsync(new TypeAheadCommitArgs<TValue>
            {
                SelectedItems = targets,
                ColumnName = col.Field,
                Value = sourceValue?.ToString() ?? string.Empty
            });
        }
        else
        {
            var committedAnyCell = false;
            foreach (var target in targets)
            {
                if (EqualityComparer<TValue>.Default.Equals(target, source))
                    continue;

                var oldValue = GetPropertyValue(target, col.Field);
                if (object.Equals(oldValue, sourceValue))
                    continue;

                if (!SetPropertyObjectValue(target, col.Field, sourceValue))
                    continue;

                committedAnyCell = true;
                if (EventsRef?.OnCellSave.HasDelegate == true)
                {
                    await EventsRef.OnCellSave.InvokeAsync(new CellSaveArgs<TValue>
                    {
                        Data = target,
                        ColumnName = col.Field,
                        Value = sourceValue
                    });
                }
            }

            if (committedAnyCell)
            {
                LogGridCellSave(col.Field, sourceValue, targets.Count);
                if (targets.Count > 1)
                {
                    RecordGridMultiSelectEditGraph(
                        editMode: "CellRangeFill",
                        field: col.Field,
                        newValue: sourceValue,
                        selectedRowCount: _selectedItems.Count,
                        selectedCellCount: _selectedCells.Count,
                        targetRowCount: targets.Count,
                        updatedCellCount: targets.Count);
                }
                await EnsureTrailingNewRowIfNeededAsync();
            }
        }

        await FocusGridHostAsync();
        await InvokeAsync(StateHasChanged);
        return true;
    }

    private List<TValue> ResolveSingleCellColumnMassEditTargets(TValue primary, GridColumn col)
    {
        if (!SingleCellColumnMassEditEnabled || !_activeCell.HasValue)
            return new List<TValue> { primary };

        var activeColumnIndex = _activeCell.Value.CellIndex;
        var activeCol = VisibleColumns.ElementAtOrDefault(activeColumnIndex);
        if (activeCol == null
            || string.IsNullOrWhiteSpace(activeCol.Field)
            || !string.Equals(activeCol.Field, col.Field, StringComparison.OrdinalIgnoreCase))
            return new List<TValue> { primary };

        var targets = new List<TValue>();
        var seen = new HashSet<TValue>();

        foreach (var selectedCell in _selectedCells.Where(c => c.CellIndex == activeColumnIndex))
        {
            var selectedItem = GetItemAtResolvedRowIndex(selectedCell.RowIndex);
            if (selectedItem != null && seen.Add(selectedItem))
                targets.Add(selectedItem);
        }

        if (seen.Add(primary))
            targets.Insert(0, primary);

        return targets.Count == 0 ? new List<TValue> { primary } : targets;
    }

    private async Task<bool> TryCommitSelectedRowOnEnterAsync(KeyboardEventArgs e)
    {
        if (!CommitSelectedRowOnEnter)
            return false;
        if (e.AltKey || e.CtrlKey || e.MetaKey || e.ShiftKey)
            return false;
        if (_isEditing || _batchEditItem != null)
            return false;
        if (_filterPopupField != null || _expressionFilterOpen || _showHeaderContextMenu || _showChooseColumnsDialog)
            return false;
        if (EventsRef?.OnRecordDoubleClick.HasDelegate != true)
            return false;
        if (_selectedItems.Count > 1)
            return false;

        TValue? item;
        int rowIndex;

        if (_selectedItems.Count == 1)
        {
            item = _lastSelectedItem != null && _selectedItems.Contains(_lastSelectedItem)
                ? _lastSelectedItem
                : _selectedItems.FirstOrDefault();

            if (item == null)
                return false;

            rowIndex = _lastSelectedItem != null && EqualityComparer<TValue>.Default.Equals(item, _lastSelectedItem)
                ? _lastSelectedRowIndex ?? ResolveRowIndex(item, 0)
                : ResolveRowIndex(item, 0);
        }
        else if (_activeCell.HasValue)
        {
            // A popup grid opened on a value that is not in the list has a
            // keyboard cursor and no selection; Enter still commits the row
            // under that cursor.
            rowIndex = _activeCell.Value.RowIndex;
            item = GetItemAtResolvedRowIndex(rowIndex);
            if (item == null)
                return false;
        }
        else
        {
            return false;
        }

        await InvokeRecordDoubleClickAsync(item, rowIndex);
        return true;
    }

    /// <summary>
    /// Fires <see cref="GridControlEvents{TValue}.TypeAheadChanged"/>
    /// with the current buffer text. Centralises the notification so
    /// every mutation path in <c>HandleKeyDown</c> emits a consistent
    /// signal. No-op when no consumer subscribes.
    /// </summary>
    private async Task NotifyTypeAheadChangedAsync()
    {
        if (EventsRef?.TypeAheadChanged.HasDelegate == true)
            await EventsRef.TypeAheadChanged.InvokeAsync(_typeAheadBuffer);
    }

    // ══════════════════════════════════════════════════════════════════════
    // ── DRAG & DROP GROUPING ─────────────────────────────────────────────
    // ══════════════════════════════════════════════════════════════════════

    private void StartColumnDrag(string colField, DragEventArgs _)
    {
        _headerSeedField = colField;
        _draggingColumnField = colField;
        _lastHeaderDragSourceField = colField;
        _lastHeaderDragStartedUtc = DateTime.UtcNow;
        _headerDragGeneration++;
        _draggingGroupChipField = null;
        _dragOverGroupArea = false;
        ClearHeaderDropIndicator();
    }

    private void EndColumnDrag()
    {
        _headerPointerFocusPending = false;
        var generation = _headerDragGeneration;
        _ = CleanupHeaderDragStateAsync(generation);
    }

    private async Task CleanupHeaderDragStateAsync(int generation)
    {
        // Browser drag event ordering may raise dragend before drop in some
        // cases. Give drop a brief window to process before clearing source.
        await Task.Delay(120);
        if (generation != _headerDragGeneration) return;

        _draggingColumnField = null;
        _dragOverGroupArea = false;
        ClearHeaderDropIndicator();
        await InvokeAsync(StateHasChanged);
    }

    private void HandleHeaderDropZoneDragOver(string targetField, bool insertAfter, DragEventArgs _)
    {
        if (!AllowColumnReorder || string.IsNullOrEmpty(_draggingColumnField)) return;
        if (string.Equals(_draggingColumnField, targetField, StringComparison.OrdinalIgnoreCase))
        {
            ClearHeaderDropIndicator();
            return;
        }

        _dragOverHeaderField = targetField;
        _dragInsertAfterTarget = insertAfter;
    }

    private void ClearHeaderDropIndicator()
    {
        _dragOverHeaderField = null;
        _dragInsertAfterTarget = false;
    }

    /// <summary>Handles a drop on a header half-zone and reorders the dragged
    /// column relative to target (left half = before, right half = after).</summary>
    private async Task HandleHeaderDropZoneDrop(string targetField, bool insertAfter, DragEventArgs _)
    {
        try
        {
            if (!AllowColumnReorder) return;

            var fromField = _draggingColumnField;
            if (string.IsNullOrEmpty(fromField))
            {
                // Fallback if dragend arrived before drop on this browser path.
                if (!string.IsNullOrEmpty(_lastHeaderDragSourceField)
                    && DateTime.UtcNow - _lastHeaderDragStartedUtc <= TimeSpan.FromSeconds(2))
                {
                    fromField = _lastHeaderDragSourceField;
                }
            }

            if (string.IsNullOrEmpty(fromField)) return;
            if (string.Equals(fromField, targetField, StringComparison.OrdinalIgnoreCase)) return;
            if (_columnsContainer == null && !AutoGenerateColumns) return;

            var resolvedInsertAfter =
                string.Equals(_dragOverHeaderField, targetField, StringComparison.OrdinalIgnoreCase)
                    ? _dragInsertAfterTarget
                    : insertAfter;

            if (ReorderEffectiveColumn(fromField, targetField, resolvedInsertAfter))
            {
                LogGridAction("ColumnReordered", $"{fromField} -> {(resolvedInsertAfter ? "after" : "before")} {targetField}", fromField);
                RecordGridDragGraph(
                    subKind: "ColumnReorder",
                    sourceLabel: $"Column:{fromField}",
                    targetLabel: $"{(resolvedInsertAfter ? "After" : "Before")} {targetField}",
                    sourceField: fromField,
                    targetField: targetField);
                StateHasChanged();
                await SaveGridSettingsAsync();
                await FireLayoutChangedAsync();
            }
        }
        finally
        {
            _headerDragGeneration++;
            _draggingColumnField = null;
            _dragOverGroupArea = false;
            ClearHeaderDropIndicator();
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    // ── HEADER CONTEXT MENU ──────────────────────────────────────────────
    // Right-click on a column header opens a small menu offering grouping,
    // expand/collapse, hide-this-column, insert-a-column (from hidden ones),
    // rename-this-column, plus print and save-as. Generic across all grids.
    // ══════════════════════════════════════════════════════════════════════

    private bool _showHeaderContextMenu;
    private string _headerContextMenuField = "";
    private string _renameColumnField = "";
    private double _headerContextMenuX;
    private double _headerContextMenuY;
    private bool _showCellContextMenu;
    private double _cellContextMenuX;
    private double _cellContextMenuY;
    private TValue? _cellContextMenuItem;
    private GridColumn? _cellContextMenuColumn;
    private string _cellContextClipboardText = "";
    private bool _hasCellContextClipboard;
    // Reserved for the upcoming "insert column" submenu (currently the parent
    // header-menu item triggers HeaderMenuInsertColumn directly without a
    // submenu; this flag will gate the submenu UI when that lands).
#pragma warning disable CS0414
    private bool _showInsertColumnSubmenu;
#pragma warning restore CS0414
    private bool _showRenameColumn;
    /// <summary>Longest description the header rename box accepts (0 = no page limit).
    /// A registered <see cref="IGridColumnCaptionLimit"/> can lower it, never raise it.</summary>
    [Parameter] public int ColumnRenameMaxLength { get; set; } = 255;
    // Limit in force for the open rename dialog; resolved before its first render.
    private int _renameColumnMaxLength;
    private string _renameColumnDraft = "";
    private bool _showPrintOptionsDialog;
    private bool _printDefaultsInitialized;
    private GridPdfOrientation _lastDefaultPrintOrientation;
    private GridPdfPageSize _lastDefaultPrintPageSize;
    private GridPdfColumnLayout _lastDefaultPrintColumnLayout;
    private bool _lastDefaultPrintGridLines = true;
    private GridPdfZoomMode _lastDefaultPrintZoomMode = GridPdfZoomMode.FitToPage;
    private int _lastDefaultPrintZoomPercent = 100;
    private GridPdfOrientation _printOrientation = GridPdfOrientation.Portrait;
    private GridPdfPageSize _printPageSize = GridPdfPageSize.Letter;
    private GridPdfColumnLayout _printColumnLayout = GridPdfColumnLayout.WrapText;
    private bool _printShowGridLines = true;
    private GridPdfZoomMode _printZoomMode = GridPdfZoomMode.FitToPage;
    private int _printZoomPercent = 100;

    /// <summary>Per-grid map of caller-supplied HeaderText overrides applied
    /// at runtime via the "Rename this column" menu item.</summary>
    private readonly Dictionary<string, string> _headerOverrides =
        new(StringComparer.Ordinal);

    /// <summary>Per-grid map of runtime visibility overrides applied via the
    /// header menu's Hide / Insert items. Keyed by Field. Mutating the
    /// underlying <see cref="GridColumn.Visible"/> [Parameter] directly is
    /// futile because Blazor resets it from the consumer's Razor template on
    /// each parent re-render — this map survives those resets.</summary>
    private readonly Dictionary<string, bool> _visibilityOverrides =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the column should render — checks the runtime
    /// override first, falls back to the column's declared <c>Visible</c>.</summary>
    internal bool IsColumnVisible(GridColumn col)
        => _visibilityOverrides.TryGetValue(col.Field, out var ov) ? ov : col.Visible;

    /// <summary>Forgets the column choices this grid holds for itself: columns shown or hidden
    /// through Choose Columns, the column panel or "Hide this column", and renamed headers. The
    /// declared <see cref="GridColumn.Visible"/> and <see cref="GridColumn.HeaderText"/> decide
    /// again. For a host that owns the layout and puts another saved layout on the same grid:
    /// those choices otherwise show on the next layout too and are saved with its next change.
    /// Sort, filters, selection, widths and order are left alone. Nothing is written to a
    /// settings store and no layout or state event is raised: the host that owns the layout
    /// saves it.</summary>
    public void ClearColumnOverrides()
    {
        // A column rebuild replays the last persisted settings (ReapplyAfterRebuildIfNeeded).
        var replayed = _lastAppliedSettings is { Visibility: not null } or { HeaderOverrides: not null };
        if (_visibilityOverrides.Count == 0 && _headerOverrides.Count == 0 && !replayed)
            return;

        _visibilityOverrides.Clear();
        _headerOverrides.Clear();
        if (replayed)
        {
            // A copy: the cached object may be the one the settings store handed over or keeps.
            var cache = CloneGridSettings(_lastAppliedSettings!);
            cache.Visibility = null;
            cache.HeaderOverrides = null;
            _lastAppliedSettings = cache;
        }
        _columnVirtualizationRenderLayout = null;
        _ = InvokeAsync(StateHasChanged);
    }

    /// <summary>Right-click on a column header opens the context menu.</summary>
    private void OpenHeaderContextMenu(MouseEventArgs e, string field)
    {
        _headerPointerFocusPending = false;
        if (!EnableHeaderContextMenu && !ShowColumnMenu)
            return;

        CloseCellContextMenu();
        _headerContextMenuField = field;
        _headerContextMenuX = e.ClientX;
        _headerContextMenuY = e.ClientY;
        _showHeaderContextMenu = true;
        OpenMenuKeyboardNav();
        _showInsertColumnSubmenu = false;
        _showRenameColumn = false;
    }

    private void CloseHeaderContextMenu()
    {
        _showHeaderContextMenu = false;
        _showInsertColumnSubmenu = false;
        _headerContextMenuField = "";
    }

    private GridColumn? CurrentHeaderColumn =>
        string.IsNullOrEmpty(_headerContextMenuField)
            ? null
            : EffectiveColumns.FirstOrDefault(c => string.Equals(c.Field, _headerContextMenuField, StringComparison.OrdinalIgnoreCase));

    private bool IsColumnGrouped(GridColumn col) =>
        _groupDescriptors.Any(g => string.Equals(g.Field, col.Field, StringComparison.OrdinalIgnoreCase));

    private bool IsHeaderColumnGrouped =>
        CurrentHeaderColumn is { } col && IsColumnGrouped(col);

    private bool CanHideHeaderColumn
    {
        get
        {
            return CurrentHeaderColumn is { } col && CanHideColumn(col);
        }
    }

    private bool CanInsertHeaderColumn =>
        AllowColumnInsert && CurrentHeaderColumn != null && !IsHeaderColumnGrouped;

    private IReadOnlyList<GridColumn> HiddenColumns =>
        EffectiveColumns.Where(c => !IsColumnVisible(c) && !string.IsNullOrEmpty(c.Field)).ToList();

    private IReadOnlyList<GridColumn> HeaderContextMenuColumns =>
        EffectiveColumns.Where(c => !string.IsNullOrWhiteSpace(c.Field)
            && !string.IsNullOrWhiteSpace(HeaderColumnDisplay(c))).ToList();

    private bool CanHideColumn(GridColumn col) =>
        col.AllowHiding
        && IsColumnVisible(col)
        && !IsColumnGrouped(col)
        // Can't hide the last visible column — grids need at least one.
        && EffectiveColumns.Count(IsColumnVisible) > 1;

    private bool CanToggleHeaderContextColumn(GridColumn col) =>
        IsColumnVisible(col) ? CanHideColumn(col) : true;

    private async Task ToggleHeaderContextColumnAsync(GridColumn col)
    {
        if (!CanToggleHeaderContextColumn(col))
            return;

        await SetColumnPanelVisibleAsync(col, !IsColumnVisible(col));
    }

    private string HeaderColumnDisplay(GridColumn? col)
    {
        if (col == null) return "";
        if (_headerOverrides.TryGetValue(col.Field, out var custom) && !string.IsNullOrEmpty(custom))
            return custom;
        return col.DisplayHeader;
    }

    private GridColumn? RenameColumn =>
        string.IsNullOrWhiteSpace(_renameColumnField)
            ? null
            : EffectiveColumns.FirstOrDefault(c => string.Equals(c.Field, _renameColumnField, StringComparison.OrdinalIgnoreCase));

    /// <summary>VB6 passes the raw column KEY as the InputBox title
    /// (FMain.frm:2418 <c>InputBox(..., MouseCtrl.ColKey(MouseCol))</c>) — not the
    /// caption and not a prettified form of it.</summary>
    private string RenameColumnDialogTitle
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_renameColumnField))
                return "Column";

            return _renameColumnField;
        }
    }

    private string RenameColumnPrompt =>
        $"Change description from \"{HeaderColumnDisplay(RenameColumn).Trim()}\" to:";

    /// <summary>Toggles grouping on the right-clicked column.</summary>
    private async Task HeaderMenuToggleGroup()
    {
        var field = _headerContextMenuField;
        CloseHeaderContextMenu();
        if (string.IsNullOrEmpty(field)) return;
        if (_groupDescriptors.Any(g => g.Field == field))
            await RemoveGroup(field);
        else
            await AddGroup(field);
    }

    private async Task HeaderMenuExpandAll()
    {
        CloseHeaderContextMenu();
        await ExpandAllGroupAsync();
    }

    private async Task HeaderMenuCollapseAll()
    {
        CloseHeaderContextMenu();
        await CollapseAllGroupAsync();
    }

    private async Task HeaderMenuHideColumn()
    {
        var col = CurrentHeaderColumn;
        CloseHeaderContextMenu();
        if (col == null || !CanHideColumn(col)) return;
        await SetColumnPanelVisibleAsync(col, false);
    }

    private void HeaderMenuToggleInsertSubmenu()
    {
        // Legacy submenu was a quick "show one of these hidden columns" picker.
        // Replaced by the Choose Columns dialog (HeaderMenuOpenChooseColumns)
        // which lists ALL columns (visible + hidden) per the legacy VB6 UX.
        _showInsertColumnSubmenu = false;
        _showRenameColumn = false;
        HeaderMenuOpenChooseColumns();
    }

    private async Task HeaderMenuInsertColumn(string field)
    {
        var col = EffectiveColumns.FirstOrDefault(c =>
            string.Equals(c.Field, field, StringComparison.OrdinalIgnoreCase));
        CloseHeaderContextMenu();
        if (col == null) return;
        await SetColumnPanelVisibleAsync(col, true);
    }

    // ── Choose Columns dialog ──────────────────────────────────────────
    // Mirrors the legacy VB6 dialog — a checkbox list of every column with
    // Move Up / Move Down / Show / Hide / Show All / Hide All / Restore
    // Default Layout actions and OK/Cancel commit.

    /// <summary>One row in the Choose Columns dialog — a working copy that the
    /// user mutates before pressing OK.</summary>
    private sealed class ChooseColumnRow
    {
        public string Field { get; init; } = "";
        public string Header { get; init; } = "";
        public bool Visible { get; set; }
        public bool CanHide { get; init; } = true;
    }

    private bool _showChooseColumnsDialog;
    private ElementReference _chooseColumnsListRef;
    private bool _focusChooseColumnsList;
    // One ElementReference per row so the SELECTED row can be focused after a keyboard move —
    // focusing is what scrolls it into view (natively, both directions). Indexer-style access
    // in the markup means a new field just adds an entry.
    private readonly Dictionary<string, ElementReference> _chooseColumnsRowRefs = new(StringComparer.Ordinal);
    private bool _scrollChooseColumnsSelectionIntoView;
    // Set per-keystroke so preventDefault only fires for keys we actually consume — a plain
    // Tab still moves focus out of the list normally.
    private bool _chooseColumnsHandledKey;
    private List<ChooseColumnRow> _chooseColumnsRows = new();
    private string _chooseColumnsSelectedField = "";

    /// <summary>Snapshot of the column order and visibility taken the first time
    /// any Choose Columns dialog opens — drives "Restore Default Layout".</summary>
    private List<string>? _originalColumnOrder;
    private Dictionary<string, bool>? _originalVisibility;

    private void CaptureOriginalLayoutOnce()
    {
        if (_originalColumnOrder != null) return;
        var snapCols = EffectiveColumns.Where(c => !string.IsNullOrEmpty(c.Field)).ToList();
        _originalColumnOrder = snapCols.Select(c => c.Field).ToList();
        _originalVisibility = snapCols.ToDictionary(c => c.Field, c => c.Visible, StringComparer.Ordinal);
    }

    private void HeaderMenuOpenChooseColumns()
    {
        if (!CanInsertHeaderColumn)
            return;

        CloseHeaderContextMenu();
        CaptureOriginalLayoutOnce();

        // Prefer the host-supplied AvailableColumns schema when present — that
        // includes legacy hidden columns the grid isn't currently rendering.
        // Fall back to whatever <GridColumn> children are wired up.
        if (AvailableColumns != null)
        {
            _chooseColumnsRows = AvailableColumns
                .Where(d => !string.IsNullOrEmpty(d.Field))
                .Select(d => new ChooseColumnRow
                {
                    Field = d.Field,
                    Header = string.IsNullOrEmpty(d.Header) ? d.Field : d.Header,
                    Visible = ResolveChooseColumnVisible(d),
                    CanHide = true
                })
                .ToList();
        }
        else
        {
            _chooseColumnsRows = EffectiveColumns
                .Where(c => !string.IsNullOrEmpty(c.Field))
                .Select(c => new ChooseColumnRow
                {
                    Field = c.Field,
                    Header = HeaderColumnDisplay(c),
                    Visible = IsColumnVisible(c),
                    CanHide = c.AllowHiding
                })
                .ToList();
        }
        _chooseColumnsRowRefs.Clear();   // refs belong to the rows of THIS open
        _chooseColumnsSelectedField = _chooseColumnsRows.FirstOrDefault()?.Field ?? "";
        _showChooseColumnsDialog = true;
        _focusChooseColumnsList = true;   // so Up/Down work immediately, without a click first
        StateHasChanged();
    }

    private void ChooseColumnsSelect(string field) => _chooseColumnsSelectedField = field;

    /// <summary>
    /// Keyboard for the Choose Columns list, mirroring the legacy dialog's grid:
    /// Up/Down move the highlight, Space ticks/unticks it, Home/End jump to the ends,
    /// Enter is OK and Escape is Cancel. Anything we consume is reported through
    /// <see cref="_chooseColumnsHandledKey"/> so the markup can preventDefault for
    /// exactly those keys (and no others).
    /// </summary>
    private async Task ChooseColumnsKeyDown(KeyboardEventArgs e)
    {
        _chooseColumnsHandledKey = true;   // assume consumed; cleared in the default arm

        var idx = _chooseColumnsRows.FindIndex(r => r.Field == _chooseColumnsSelectedField);
        _scrollChooseColumnsSelectionIntoView = true;   // cleared below for keys we don't consume

        switch (e.Key)
        {
            case "ArrowDown":
                if (_chooseColumnsRows.Count > 0)
                    _chooseColumnsSelectedField = _chooseColumnsRows[Math.Min(idx + 1, _chooseColumnsRows.Count - 1)].Field;
                break;

            case "ArrowUp":
                if (_chooseColumnsRows.Count > 0)
                    _chooseColumnsSelectedField = _chooseColumnsRows[Math.Max(idx - 1, 0)].Field;
                break;

            case "Home":
                if (_chooseColumnsRows.Count > 0)
                    _chooseColumnsSelectedField = _chooseColumnsRows[0].Field;
                break;

            case "End":
                if (_chooseColumnsRows.Count > 0)
                    _chooseColumnsSelectedField = _chooseColumnsRows[^1].Field;
                break;

            case " ":
            case "Spacebar":
                if (idx >= 0 && _chooseColumnsRows[idx].CanHide)
                    _chooseColumnsRows[idx].Visible = !_chooseColumnsRows[idx].Visible;
                break;

            case "Enter":
                await ChooseColumnsOk();
                return;

            case "Escape":
                ChooseColumnsCancel();
                return;

            default:
                _chooseColumnsHandledKey = false;   // let Tab et al. behave normally
                _scrollChooseColumnsSelectionIntoView = false;
                return;
        }

        StateHasChanged();
    }

    private bool ResolveChooseColumnVisible(ChooseColumnDescriptor descriptor) =>
        _visibilityOverrides.TryGetValue(descriptor.Field, out var visible)
            ? visible
            : descriptor.Visible;

    private static void ChooseColumnsSetVisible(ChooseColumnRow row, ChangeEventArgs e)
    {
        if (!row.CanHide)
        {
            row.Visible = true;
            return;
        }

        row.Visible = e.Value switch
        {
            bool value => value,
            string text when bool.TryParse(text, out var value) => value,
            _ => row.Visible
        };
    }

    private ChooseColumnRow? CurrentChooseRow =>
        _chooseColumnsRows.FirstOrDefault(r => r.Field == _chooseColumnsSelectedField);

    private void ChooseColumnsMoveUp()
    {
        var idx = _chooseColumnsRows.FindIndex(r => r.Field == _chooseColumnsSelectedField);
        if (idx <= 0) return;
        var item = _chooseColumnsRows[idx];
        _chooseColumnsRows.RemoveAt(idx);
        _chooseColumnsRows.Insert(idx - 1, item);
    }

    private void ChooseColumnsMoveDown()
    {
        var idx = _chooseColumnsRows.FindIndex(r => r.Field == _chooseColumnsSelectedField);
        if (idx < 0 || idx >= _chooseColumnsRows.Count - 1) return;
        var item = _chooseColumnsRows[idx];
        _chooseColumnsRows.RemoveAt(idx);
        _chooseColumnsRows.Insert(idx + 1, item);
    }

    private void ChooseColumnsShow()
    {
        var row = CurrentChooseRow;
        if (row != null) row.Visible = true;
    }

    private void ChooseColumnsHide()
    {
        var row = CurrentChooseRow;
        if (row is { CanHide: true }) row.Visible = false;
    }

    private void ChooseColumnsShowAll()
    {
        foreach (var r in _chooseColumnsRows) r.Visible = true;
    }

    private void ChooseColumnsHideAll()
    {
        foreach (var r in _chooseColumnsRows)
            if (r.CanHide)
                r.Visible = false;
    }

    private void ChooseColumnsRestoreDefault()
    {
        // Preferred path: host supplied a factory-default schema (e.g. from a
        // layout service). Reset each listed column's checked state + order to
        // match it; columns the default doesn't mention are left as-is. The grid
        // stays general-purpose — it just applies whatever the host handed in.
        if (DefaultColumns != null)
        {
            var defaults = DefaultColumns.Where(d => !string.IsNullOrEmpty(d.Field)).ToList();
            var defVisByField = new Dictionary<string, bool>(StringComparer.Ordinal);
            var defOrderByField = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < defaults.Count; i++)
            {
                defVisByField[defaults[i].Field] = defaults[i].Visible;
                if (!defOrderByField.ContainsKey(defaults[i].Field))
                    defOrderByField[defaults[i].Field] = i;
            }

            foreach (var row in _chooseColumnsRows)
            {
                if (defVisByField.TryGetValue(row.Field, out var vis))
                    row.Visible = vis;
                if (!row.CanHide)
                    row.Visible = true;
            }

            _chooseColumnsRows = _chooseColumnsRows
                .Select((r, idx) => (r, idx))
                .OrderBy(t => defOrderByField.TryGetValue(t.r.Field, out var o) ? o : int.MaxValue)
                .ThenBy(t => t.idx)
                .Select(t => t.r)
                .ToList();

            _chooseColumnsSelectedField = _chooseColumnsRows.FirstOrDefault()?.Field ?? "";
            return;
        }

        // Host supplied the full AvailableColumns universe (visible + hidden).
        // The grid only renders the VISIBLE columns as <GridColumn> children, so
        // its live `Columns` collection — and the _originalColumnOrder snapshot
        // taken from it — omit the hidden ones. Restoring from `Columns` would
        // therefore DROP every hidden column out of the dialog (the truncated
        // list bug). Rebuild from AvailableColumns so the full set survives a
        // restore. (The DefaultColumns path above handles true factory-default
        // verdicts when a host wires it; this is the no-DefaultColumns safety net.)
        if (AvailableColumns != null)
        {
            _chooseColumnsRows = AvailableColumns
                .Where(d => !string.IsNullOrEmpty(d.Field))
                .Select(d => new ChooseColumnRow
                {
                    Field = d.Field,
                    Header = string.IsNullOrEmpty(d.Header) ? d.Field : d.Header,
                    Visible = d.Visible,
                    CanHide = true
                })
                .ToList();
            _chooseColumnsSelectedField = _chooseColumnsRows.FirstOrDefault()?.Field ?? "";
            return;
        }

        if (_originalColumnOrder == null || _originalVisibility == null) return;
        var byField = EffectiveColumns
            .Where(c => !string.IsNullOrEmpty(c.Field))
            .GroupBy(c => c.Field, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        _chooseColumnsRows = _originalColumnOrder
            .Where(byField.ContainsKey)
            .Select(f => new ChooseColumnRow
            {
                Field = f,
                Header = HeaderColumnDisplay(byField[f]),
                Visible = _originalVisibility.TryGetValue(f, out var v) ? v : byField[f].Visible,
                CanHide = byField[f].AllowHiding
            })
            .ToList();
        _chooseColumnsSelectedField = _chooseColumnsRows.FirstOrDefault()?.Field ?? "";
    }

    private void ChooseColumnsCancel()
    {
        _showChooseColumnsDialog = false;
        _chooseColumnsRows.Clear();
        _chooseColumnsSelectedField = "";
        StateHasChanged();
    }

    private async Task ChooseColumnsOk()
    {
        var snapshot = _chooseColumnsRows
            .Select(r => new ChooseColumnDescriptor
            {
                Field = r.Field,
                Header = r.Header,
                Visible = r.CanHide ? r.Visible : true
            })
            .ToList();

        var layoutSnapshot = BuildChooseColumnsSnapshotSettings(snapshot);

        foreach (var item in snapshot)
            _visibilityOverrides[item.Field] = item.Visible;

        if (OnColumnsChosen.HasDelegate)
        {
            // Host owns the visual layout (e.g. FAssembly with its saved-layout
            // dict + version bump that triggers a rebuild). Hand off, then ALSO
            // persist via the configured store so the user's pick survives
            // logout — using the dialog SNAPSHOT directly because the host's
            // re-render is async and the live `Columns` collection still
            // reflects the pre-OK order at this moment.
            await OnColumnsChosen.InvokeAsync(new ChooseColumnsResult { Columns = snapshot });
            await SaveSnapshotSettingsAsync(snapshot);
        }
        else
        {
            // Built-in path for grids that just declare their columns inline:
            // apply visibility overrides + reorder the underlying column list.
            ApplyEffectiveColumnOrder(snapshot.Select(r => r.Field));
            await SaveSnapshotSettingsAsync(snapshot);
            await FireLayoutChangedAsync(layoutSnapshot);
        }

        _showChooseColumnsDialog = false;
        _chooseColumnsRows.Clear();
        _chooseColumnsSelectedField = "";
        StateHasChanged();
    }

    private async Task HeaderMenuStartRename()
    {
        var col = CurrentHeaderColumn;
        if (col?.AllowRenaming != true) return;
        _showHeaderContextMenu = false;
        _showInsertColumnSubmenu = false;
        // TextBoxControl reads MaxLength on its first render, so resolve it first.
        var maxLength = await ResolveColumnRenameMaxLengthAsync(col.Field);
        if (!ReferenceEquals(CurrentHeaderColumn, col) || !col.AllowRenaming) return;
        _renameColumnField = col.Field;
        _renameColumnDraft = "";
        _renameColumnMaxLength = maxLength;
        _showRenameColumn = true;
    }

    /// <summary>The page limit and the host's storage limit, whichever is smaller; 0 = none.</summary>
    private async Task<int> ResolveColumnRenameMaxLengthAsync(string field)
    {
        var pageLimit = Math.Max(0, ColumnRenameMaxLength);
        if (Services?.GetService(typeof(IGridColumnCaptionLimit)) is not IGridColumnCaptionLimit host)
            return pageLimit;
        int? hostLimit;
        try
        {
            hostLimit = await host.GetMaxLengthAsync(field);
        }
        catch (Exception ex)
        {
            var logger = (Services.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory))
                    as Microsoft.Extensions.Logging.ILoggerFactory)?
                .CreateLogger("Fx.ControlKit.Grid.GridControl");
            if (logger != null)
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, ex,
                    "Column caption limit lookup failed for '{Field}'; the rename box keeps ColumnRenameMaxLength ({Limit}).",
                    field, pageLimit);
            return pageLimit;
        }
        if (hostLimit is not > 0) return pageLimit;
        return pageLimit == 0 ? hostLimit.Value : Math.Min(pageLimit, hostLimit.Value);
    }

    private Task HeaderMenuRenameKeyDown(KeyboardEventArgs e)
    {
        // TextBoxControl publishes the complete browser draft before this callback.
        if (e.Key is "Enter" or "NumpadEnter") return HeaderMenuCommitRename();
        if (e.Key == "Escape") HeaderMenuCancelRename();
        return Task.CompletedTask;
    }

    private async Task HeaderMenuCommitRename()
    {
        var field = _renameColumnField;
        var canRename = RenameColumn?.AllowRenaming == true;
        var draft = _renameColumnDraft?.Trim() ?? "";
        var maxLength = _renameColumnMaxLength;
        if (maxLength > 0 && draft.Length > maxLength)
            draft = draft[..maxLength];
        HeaderMenuCancelRename();
        if (!canRename || string.IsNullOrEmpty(field)) return;
        // VB6 FMain.frm:2419 `If s <> "" Then` — OK on an empty box is a no-op.
        // Load-bearing now that the box opens empty: without it, OK straight after
        // opening would wipe the caption the user is looking at.
        if (string.IsNullOrEmpty(draft)) return;
        _headerOverrides[field] = draft;
        StateHasChanged();
        await SaveGridSettingsAsync();
        await FireLayoutChangedAsync();
    }

    private void HeaderMenuCancelRename()
    {
        _showRenameColumn = false;
        _renameColumnField = "";
        _renameColumnDraft = "";
        _renameColumnMaxLength = 0;
    }

    // ══════════════════════════════════════════════════════════════════════
    // ── CONTEXT-MENU KEYBOARD NAVIGATION ─────────────────────────────────
    // ══════════════════════════════════════════════════════════════════════
    // These menus are <button>s in a div, so Up/Down movement is driven here.
    // Enter and Space are left alone deliberately — a focused <button> already
    // fires its click on both, and swallowing them would break activation.

    private ElementReference _headerMenuElement;
    private ElementReference _cellMenuElement;
    private bool _focusMenuPending;

    private void OpenMenuKeyboardNav()
    {
        _focusMenuPending = true;
    }

    private async Task HandleMenuKeyDownAsync(KeyboardEventArgs e)
    {
        var menu = _showHeaderContextMenu ? _headerMenuElement
                 : _showCellContextMenu ? _cellMenuElement
                 : default;

        string mode;
        switch (e.Key)
        {
            case "ArrowDown": mode = "next"; break;
            case "ArrowUp": mode = "prev"; break;
            case "Home": mode = "first"; break;
            case "End": mode = "last"; break;
            case "Enter":
            case " ":
                await ActivateMenuItemAsync(menu);
                return;
            case "Escape":
                CloseHeaderContextMenu();
                CloseCellContextMenu();
                await FocusGridHostAsync();
                return;
            default:
                return;
        }

        await FocusMenuItemAsync(menu, mode);
    }

    private async Task ActivateMenuItemAsync(ElementReference menu)
    {
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("activateMenuItem", menu);
        }
        catch (Exception)
        {
        }
    }

    private async Task FocusMenuItemAsync(ElementReference menu, string mode)
    {
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            await _gridJsModule.InvokeVoidAsync("focusMenuItem", menu, mode);
        }
        catch (Exception)
        {
            // Without the module the menu still works by mouse and by Tab —
            // only the arrow-key shortcut is lost.
        }
    }

    private async Task HeaderMenuBestFitColumn()
    {
        var col = CurrentHeaderColumn;
        CloseHeaderContextMenu();
        if (col == null)
            return;

        var modeChanged = await ExitPageWidthForManualSizingAsync();
        await AutoFitCoreAsync(new List<GridColumn> { col }, persist: true, forceStateRender: modeChanged);
    }

    private async Task HeaderMenuBestFitAllColumns()
    {
        CloseHeaderContextMenu();
        var modeChanged = EffectiveWidthMode != GridWidthMode.FitColumns || IsPageWidth;
        _runtimeWidthMode = GridWidthMode.FitColumns;
        if (IsPageWidth)
        {
            _runtimePageWidth = false;
            _lastPageWidthSignature = "";
            _pageWidthFitPending = false;
            await UnregisterPageWidthObserverAsync();
            if (PageWidthChanged.HasDelegate)
                await PageWidthChanged.InvokeAsync(false);
        }
        await AutoFitCoreAsync(Columns.Where(IsColumnVisible).ToList(), persist: true, forceStateRender: modeChanged);
    }

    private async Task HeaderMenuBestFitToGrid()
    {
        CloseHeaderContextMenu();
        if (IsPageWidth)
        {
            _runtimePageWidth = false;
            _lastPageWidthSignature = "";
            _pageWidthFitPending = false;
            await UnregisterPageWidthObserverAsync();
            if (PageWidthChanged.HasDelegate)
                await PageWidthChanged.InvokeAsync(false);
        }
        await FitColumnsToGridAsync();
    }

    private async Task HeaderMenuTogglePageWidth()
    {
        CloseHeaderContextMenu();
        await SetPageWidthAsync(!IsPageWidth, persist: true);
    }

    /// <summary>Enables or disables Page Width mode: when enabled, visible columns are fitted
    /// to their content and proportionally scaled up or down to fill the container width;
    /// when disabled, columns size to their best-fit content widths without auto-filling
    /// remaining grid space.</summary>
    public async Task SetPageWidthAsync(bool enabled, bool persist = false)
    {
        _runtimePageWidth = enabled;
        _runtimeWidthMode = enabled ? GridWidthMode.FillAvailable : GridWidthMode.FitColumns;
        if (PageWidthChanged.HasDelegate)
            await PageWidthChanged.InvokeAsync(enabled);

        if (enabled)
        {
            await EnsurePageWidthObserverRegisteredAsync();
            await FitColumnsToPageWidthCoreAsync(persist: persist, forceStateRender: true);
            _lastPageWidthSignature = BuildPageWidthSignature();
            _pageWidthFitPending = false;
        }
        else
        {
            _lastPageWidthSignature = "";
            _pageWidthFitPending = false;
            await UnregisterPageWidthObserverAsync();
            await AutoFitCoreAsync(Columns.Where(IsColumnVisible).ToList(), persist: persist, forceStateRender: true);
        }
    }

    /// <summary>Fits all visible columns to the container's Page Width using content best fit
    /// combined with proportional increase or decrease.</summary>
    public Task FitColumnsToPageWidthAsync() => SetPageWidthAsync(true, persist: false);

    [JSInvokable]
    public async Task OnPageWidthContainerResizedAsync(double containerWidth)
    {
        if (_bestFitOnLoadAwaitingLayout && !IsPageWidth)
        {
            // A BestFitOnLoad grid that was hidden now has a size: the next after-render fits it.
            _bestFitOnLoadLayoutChanged = true;
            await InvokeAsync(StateHasChanged);
            return;
        }
        if (!IsPageWidth || _applyingPageWidth)
            return;
        await FitColumnsToPageWidthCoreAsync(persist: false);
    }

    private bool _lastPageWidthParam;
    private GridWidthMode _lastWidthModeParam = GridWidthMode.FillAvailable;
    private bool? _runtimePageWidth;
    private GridWidthMode? _runtimeWidthMode;
    private bool _pageWidthFitPending;
    private bool _applyingPageWidth;
    private bool _pageWidthObserverRegistered;
    private string _lastPageWidthSignature = "";

    private string BuildPageWidthSignature()
    {
        var cols = string.Join("|", VisibleColumns.Select(c =>
            $"{c.Field}:{HeaderColumnDisplay(c)}:{c.AllowAutoFit}:{c.MinWidth}:{c.MaxWidth}"));
        return $"{cols}#{_groupDescriptors.Count}#{GetCurrentDataSourceCount()}";
    }

    private enum BestFitOnLoadState { Pending, FittedWithoutRows, Done }
    private BestFitOnLoadState _bestFitOnLoadState;

    /// <summary>CssClass token a BestFitOnLoad grid carries until its opening fit has sized the columns: the
    /// grid is laid out (so it can be measured) but not painted, so it never shows at its declared widths
    /// first. A host that sizes itself from the grid (a pane that hugs it) can hide with it, e.g.
    /// <c>.my-pane:has(.fx-grid-fitting) { visibility: hidden; }</c>.</summary>
    public const string OpeningBestFitCssClass = "fx-grid-fitting";

    // Until the opening fit has run on a laid-out grid. A grid whose browser side cannot watch for its size
    // (no observer) is shown rather than left hidden.
    private bool IsAwaitingOpeningBestFit =>
        BestFitOnLoad
        && !IsPageWidth
        && _bestFitOnLoadState == BestFitOnLoadState.Pending
        && AutoFitUseDomMeasurement
        && !(_bestFitOnLoadAwaitingLayout && !_pageWidthObserverRegistered)
        && Columns.Any(IsColumnVisible);
    // The column instances the opening fit sized: a column set that shares none of them was replaced.
    private HashSet<GridColumn>? _bestFitOnLoadColumns;
    private bool _bestFitOnLoadAwaitingLayout;
    private bool _bestFitOnLoadLayoutChanged;
    private bool _bestFitOnLoadRunning;
    private bool _bestFitOnLoadRecheck;
    // Moves on with each SetStateAsync: a fit measured before it does not stand for the restored view.
    private int _bestFitOnLoadGeneration;
    // Widths the user set (a drag, the header menu) or saved settings restored, by field: such a column keeps its
    // width while it still has it (a width carried to a re-created column counts; an estimate or a reset does not).
    private readonly Dictionary<string, double> _userColumnWidths = new(StringComparer.Ordinal);

    private void RememberUserColumnWidth(GridColumn col)
    {
        if (!string.IsNullOrEmpty(col.Field) && col.RuntimeWidth is double width)
            _userColumnWidths[col.Field] = width;
    }

    // While Page Width is on, the columns it sizes (the shown ones) carry its widths, not the opening fit's; a
    // hidden or grouped-away column still carries the opening fit's.
    private bool IsPageWidthSized(GridColumn col) => IsPageWidth && VisibleColumns.Contains(col);

    private bool IsUserSizedColumn(GridColumn col)
        => !string.IsNullOrEmpty(col.Field)
           && col.RuntimeWidth is double width
           && _userColumnWidths.TryGetValue(col.Field, out var user)
           && Math.Abs(width - user) < 0.5;

    // SetStateAsync replaces the widths: the restored ones are the user's, and the columns it leaves without one
    // open on Best Fit again.
    private void ResetBestFitOnLoadForRestoredState()
    {
        _userColumnWidths.Clear();
        _bestFitOnLoadGeneration++;
        if (!BestFitOnLoad)
            return;
        _bestFitOnLoadState = BestFitOnLoadState.Pending;
        _bestFitOnLoadColumns = null;
    }

    // Page Width takes precedence, and turning it off later is the user's own sizing, not the opening fit.
    private void MarkBestFitOnLoadSettled()
    {
        if (!BestFitOnLoad)
            return;
        _bestFitOnLoadState = BestFitOnLoadState.Done;
        _bestFitOnLoadAwaitingLayout = false;
        _bestFitOnLoadColumns = Columns.Where(IsColumnVisible).ToHashSet();
    }

    // A null DataSource, a lazy sequence and an ItemsProvider grid whose first window has not arrived have no rows yet.
    private bool BestFitOnLoadHasRows()
    {
        if (UsesItemsProvider)
            return _providerWindowItems.Count > 0;
        var count = GetCurrentDataSourceCount();
        if (count >= 0)
            return count > 0;
        try
        {
            return DataSource?.Any() == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // BestFitOnLoad: the header menu's Best Fit All Columns without saving the widths, once the grid is laid out
    // and shows rows; again once when the first rows arrive after a fit without rows, and when the column set is
    // replaced. Render passes overlap while one waits on the browser: one fit runs at a time, and a pass that
    // came in meanwhile is looked at again when it ends.
    private async Task SyncBestFitOnLoadAfterRenderAsync()
    {
        if (_bestFitOnLoadRunning)
        {
            _bestFitOnLoadRecheck = true;
            return;
        }
        _bestFitOnLoadRunning = true;
        try
        {
            do
            {
                _bestFitOnLoadRecheck = false;
                await SyncBestFitOnLoadCoreAsync();
            }
            while (_bestFitOnLoadRecheck);
        }
        finally
        {
            _bestFitOnLoadRunning = false;
        }
    }

    private async Task SyncBestFitOnLoadCoreAsync()
    {
        if (!BestFitOnLoad)
        {
            // Turned off while it waited to be shown: drop the observer it kept.
            await StopAwaitingLayoutAsync();
            return;
        }
        if (_columnUpdateDepth != 0)
            return;
        var visible = Columns.Where(IsColumnVisible).ToList();
        if (visible.Count == 0)
            return;
        if (IsPageWidth)
        {
            MarkBestFitOnLoadSettled();
            return;
        }

        var replaced = _bestFitOnLoadColumns != null && !visible.Any(_bestFitOnLoadColumns.Contains);
        var hasRows = BestFitOnLoadHasRows();
        if (!replaced && (_bestFitOnLoadState == BestFitOnLoadState.Done
                          || (_bestFitOnLoadState == BestFitOnLoadState.FittedWithoutRows && !hasRows)))
        {
            // Nothing left to fit (the rows went while it waited to be shown): drop the observer.
            await StopAwaitingLayoutAsync();
            return;
        }
        // Hidden: measure again only when the observer reports a size (or could not be registered).
        if (_bestFitOnLoadAwaitingLayout && _pageWidthObserverRegistered && !_bestFitOnLoadLayoutChanged)
            return;
        _bestFitOnLoadLayoutChanged = false;

        var generation = _bestFitOnLoadGeneration;
        var (laidOut, widthsChanged) = await BestFitOnLoadFitAsync(visible, generation);
        if (generation != _bestFitOnLoadGeneration)
        {
            // A state was restored while the browser measured: fit the restored view instead (the measurement
            // used the observer's report of a grid just shown, so the recheck may measure again).
            _bestFitOnLoadLayoutChanged = true;
            _bestFitOnLoadRecheck = true;
            return;
        }
        if (!laidOut)
        {
            // Not laid out (a hidden tab or pane): fitting now would size every column to nothing.
            // The container observer reports the size the grid gets when it is shown.
            var wasHidden = IsAwaitingOpeningBestFit;
            _bestFitOnLoadAwaitingLayout = true;
            await EnsurePageWidthObserverRegisteredAsync(untilShown: true);
            if (wasHidden != IsAwaitingOpeningBestFit)
                await InvokeAsync(StateHasChanged);
            return;
        }

        // The fitted widths and the end of the hidden opening land in one render, so the grid is first
        // painted at its fitted size.
        var hidden = IsAwaitingOpeningBestFit;
        _bestFitOnLoadState = hasRows ? BestFitOnLoadState.Done : BestFitOnLoadState.FittedWithoutRows;
        _bestFitOnLoadColumns = visible.ToHashSet();
        await StopAwaitingLayoutAsync();
        if (widthsChanged || hidden != IsAwaitingOpeningBestFit)
            await InvokeAsync(StateHasChanged);
    }

    private async Task StopAwaitingLayoutAsync()
    {
        if (!_bestFitOnLoadAwaitingLayout)
            return;
        _bestFitOnLoadAwaitingLayout = false;
        // Page Width keeps the observer for its own fits.
        if (!IsPageWidth)
            await UnregisterPageWidthObserverAsync();
    }

    // The opening fit: Best Fit All Columns over the columns the user has not sized. LaidOut is false when the
    // browser measured a grid that is not laid out (the measurement reports the scroll area's width when it is);
    // WidthsChanged when the caller must render the widths it set.
    private async Task<(bool LaidOut, bool WidthsChanged)> BestFitOnLoadFitAsync(List<GridColumn> visible, int generation)
    {
        var targets = visible.Where(c => c.AllowAutoFit && !IsUserSizedColumn(c)).ToList();
        if (targets.Count == 0)
            return (true, false);

        var rows = BuildAutoFitRows(out var rowsAreView);
        var sampleSize = Math.Max(1, AutoFitSampleSize);
        var sample = rows.Count > sampleSize ? rows.GetRange(0, sampleSize) : rows;
        var measured = await MeasureColumnContentWidthsAsync(targets, rowsAreView ? rows : null);
        if (generation != _bestFitOnLoadGeneration)
            return (true, false);
        if (_autoFitMeasuredContainerPx == 0)
            return (false, false);

        // While the browser measured: Page Width turned on, or a width restored or set by the user, wins.
        if (!BestFitOnLoad || IsPageWidth)
            return (true, false);
        targets = targets.Where(c => IsColumnVisible(c) && !IsUserSizedColumn(c)).ToList();
        var changes = ColumnAutoFit.ComputeBestFit(
            BuildAutoFitTargets(targets, sample), measured, AutoFitMinWidth, AutoFitMaxWidth, _autoFitCeilingPx, AutoFitWidthScale);
        foreach (var change in changes)
            targets[change.Index].RuntimeWidth = change.NewWidth;

        var modeChanged = EffectiveWidthMode != GridWidthMode.FitColumns;
        if (modeChanged)
            _runtimeWidthMode = GridWidthMode.FitColumns;
        return (true, changes.Count > 0 || modeChanged);
    }

    private async Task SyncPageWidthAfterRenderAsync()
    {
        if (IsPageWidth)
        {
            await EnsurePageWidthObserverRegisteredAsync();
            if (_columnUpdateDepth == 0 && !_applyingPageWidth && VisibleColumns.Any())
            {
                var sig = BuildPageWidthSignature();
                if (_pageWidthFitPending || !string.Equals(sig, _lastPageWidthSignature, StringComparison.Ordinal))
                {
                    _lastPageWidthSignature = sig;
                    _pageWidthFitPending = false;
                    await FitColumnsToPageWidthCoreAsync(persist: false);
                }
            }
        }
        else
        {
            _lastPageWidthSignature = "";
            _pageWidthFitPending = false;
            // A hidden BestFitOnLoad grid keeps the observer until it is shown and fitted.
            if (!_bestFitOnLoadAwaitingLayout)
                await UnregisterPageWidthObserverAsync();
        }
    }

    /// <param name="untilShown">For a BestFitOnLoad grid waiting to be shown: the observer also reports the width
    /// the grid has when it registers and a width it gets again after being hidden, not only a change of width.</param>
    private async Task EnsurePageWidthObserverRegisteredAsync(bool untilShown = false)
    {
        if (_pageWidthObserverRegistered || !AutoFitUseDomMeasurement)
            return;
        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            _gridDotNetRef ??= DotNetObjectReference.Create(this);
            await _gridJsModule.InvokeVoidAsync("registerGridPageWidthObserver", _gridHostElement, ColumnAutoFitDomOptions.Grid.Scroller, _gridDotNetRef, untilShown);
            _pageWidthObserverRegistered = true;
        }
        catch (Exception)
        {
        }
    }

    private async Task UnregisterPageWidthObserverAsync()
    {
        if (!_pageWidthObserverRegistered)
            return;
        _pageWidthObserverRegistered = false;
        if (_gridJsModule == null)
            return;
        try
        {
            await _gridJsModule.InvokeVoidAsync("unregisterGridPageWidthObserver", _gridHostElement);
        }
        catch (Exception)
        {
        }
    }

    private async Task<bool> ExitPageWidthForManualSizingAsync()
    {
        if (!IsPageWidth)
            return false;

        // The widths Page Width gave stay on screen as the user's own sizing (as turning it off from the menu).
        foreach (var visibleCol in VisibleColumns)
        {
            if (!visibleCol.RuntimeWidth.HasValue)
            {
                var px = GetColumnWidthPx(visibleCol);
                if (px > 0)
                    visibleCol.RuntimeWidth = px;
            }
            RememberUserColumnWidth(visibleCol);
        }

        _runtimePageWidth = false;
        _runtimeWidthMode = GridWidthMode.FitColumns;
        _lastPageWidthSignature = "";
        _pageWidthFitPending = false;
        await UnregisterPageWidthObserverAsync();
        if (PageWidthChanged.HasDelegate)
            await PageWidthChanged.InvokeAsync(false);
        return true;
    }

    private async Task<double> ResolveAvailableDataColumnsWidthAsync()
    {
        double available = 0;
        try
        {
            if (AutoFitUseDomMeasurement)
            {
                _gridJsModule ??= await ImportGridJsModuleAsync();
                available = await ColumnAutoFit.MeasureAvailableWidthAsync(_gridJsModule, _gridHostElement, ColumnAutoFitDomOptions.Grid);
            }
        }
        catch
        {
        }

        var measured = available > 0;
        if (available <= 0 && _autoFitCeilingPx > 80)
            available = _autoFitCeilingPx;
        if (available <= 0)
            return 0;

        if (!measured)
        {
            if (ShowCheckboxColumn) available -= 50;
            if (ShowRowReorderColumn) available -= RowReorderColumnWidth;
            if (ShowRowSelectorHandleColumn) available -= ResolvedRowSelectorHandleWidth;
            if (ShowDetailExpandColumn) available -= 36;
            if (AllowGrouping && HideGroupedColumns && GroupedLayoutColumns.Count > 0)
            {
                foreach (var gcol in GroupedLayoutColumns)
                {
                    var w = GetColumnWidthPx(gcol);
                    available -= w > 0 ? w : ColumnAutoFit.FallbackWidthPx;
                }
            }
        }
        return Math.Max(0, available);
    }

    private async Task FitColumnsToPageWidthCoreAsync(bool persist, bool forceStateRender = false)
    {
        if (!AllowColumnAutoFit || _applyingPageWidth)
            return;

        var targets = VisibleColumns.ToList();
        if (targets.Count == 0)
        {
            if (forceStateRender)
                await InvokeAsync(StateHasChanged);
            return;
        }

        _applyingPageWidth = true;
        try
        {
            var rows = BuildAutoFitRows(out var rowsAreView);
            var sampleSize = Math.Max(1, AutoFitSampleSize);
            var sample = rows.Count > sampleSize ? rows.GetRange(0, sampleSize) : rows;
            var autoFitCols = targets.Where(c => c.AllowAutoFit).ToList();
            var measured = autoFitCols.Count > 0
                ? await MeasureColumnContentWidthsAsync(autoFitCols, rowsAreView ? rows : null)
                : null;
            if (sample.Count == 0 && autoFitCols.Count > 0)
            {
                var floored = measured != null
                    ? new Dictionary<string, double>(measured, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var col in autoFitCols)
                {
                    if (string.IsNullOrEmpty(col.Field)) continue;
                    var authored = ColumnAutoFit.TryParseWidthPx(col.Width) ?? 0;
                    if (authored <= 0) continue;
                    var hdr = floored.TryGetValue(col.Field, out var m) && m > 0
                        ? m
                        : ColumnAutoFit.EstimateWidth(HeaderColumnDisplay(col), null, col.Type == ColumnType.Number, ModernHeaderAllowancePx(col));
                    floored[col.Field] = Math.Max(hdr, authored);
                }
                measured = floored;
            }
            var available = await ResolveAvailableDataColumnsWidthAsync();
            if (available <= 0)
            {
                if (forceStateRender)
                    await InvokeAsync(StateHasChanged);
                return;
            }

            var changes = ColumnAutoFit.ComputePageWidth(
                BuildAutoFitTargets(targets, sample),
                measured,
                available,
                AutoFitMinWidth,
                AutoFitMaxWidth,
                _autoFitCeilingPx,
                AutoFitWidthScale);

            var applied = false;
            foreach (var change in changes)
            {
                var col = targets[change.Index];
                var old = change.OldWidth;
                var width = change.NewWidth;
                if (persist && EventsRef?.ColumnResizing.HasDelegate == true)
                {
                    var resizing = new ResizeEventArgs { Field = col.Field, OldWidth = old, NewWidth = width };
                    await EventsRef.ColumnResizing.InvokeAsync(resizing);
                    if (resizing.Cancel)
                        continue;
                }
                col.RuntimeWidth = width;
                applied = true;
                if (persist && EventsRef?.ColumnResized.HasDelegate == true)
                {
                    await EventsRef.ColumnResized.InvokeAsync(
                        new ResizeEventArgs { Field = col.Field, OldWidth = old, NewWidth = width });
                }
            }

            if (persist)
            {
                await SaveGridSettingsAsync();
                await FireLayoutChangedAsync();
            }
            if (applied || forceStateRender)
                await InvokeAsync(StateHasChanged);
        }
        finally
        {
            _applyingPageWidth = false;
        }
    }

    /// <summary>Scales every visible column proportionally so together they exactly fill the
    /// grid's available width — unlike Best Fit, which sizes each column to its content.
    /// The maths is <see cref="ColumnAutoFit.ComputeFitToWidth"/>, shared with TreeGridControl.</summary>
    public async Task FitColumnsToGridAsync()
    {
        var targets = VisibleColumns.ToList();
        if (targets.Count == 0)
            return;

        var available = await ResolveAvailableDataColumnsWidthAsync();
        if (available <= 0)
            return;

        var changes = ColumnAutoFit.ComputeFitToWidth(
            BuildAutoFitTargets(targets, null), available, AutoFitMinWidth, AutoFitMaxWidth, _autoFitCeilingPx);
        if (changes.Count == 0)
            return;

        foreach (var change in changes)
        {
            var col = targets[change.Index];
            var old = change.OldWidth;
            var width = change.NewWidth;
            if (EventsRef?.ColumnResizing.HasDelegate == true)
            {
                var resizing = new ResizeEventArgs { Field = col.Field, OldWidth = old, NewWidth = width };
                await EventsRef.ColumnResizing.InvokeAsync(resizing);
                if (resizing.Cancel)
                    continue;
            }
            col.RuntimeWidth = width;
            RememberUserColumnWidth(col);
            if (EventsRef?.ColumnResized.HasDelegate == true)
                await EventsRef.ColumnResized.InvokeAsync(
                    new ResizeEventArgs { Field = col.Field, OldWidth = old, NewWidth = width });
        }

        await SaveGridSettingsAsync();
        await FireLayoutChangedAsync();
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>Scales the visible columns in proportion, growing or shrinking them, so the grid is
    /// <paramref name="gridWidthPx"/> wide: what a host calls when the user resizes the pane that holds a
    /// grid as wide as its columns (a splitter's OnResizeCommitted). Columns with AllowAutoFit off (tick
    /// boxes, icons) keep their widths; the rest keep their bounds, and when they cannot shrink further the
    /// grid scrolls. The widths count as the user's, as a drag on a column divider does.</summary>
    public async Task ScaleColumnsToWidthAsync(double gridWidthPx)
    {
        if (!double.IsFinite(gridWidthPx) || gridWidthPx <= 0)
            return;
        var targets = VisibleColumns.ToList();
        if (targets.Count == 0)
            return;

        double available = 0;
        if (AutoFitUseDomMeasurement)
        {
            try
            {
                _gridJsModule ??= await ImportGridJsModuleAsync();
                available = await ColumnAutoFit.MeasureAvailableWidthAsync(_gridJsModule, _gridHostElement, ColumnAutoFitDomOptions.Grid, gridWidthPx);
            }
            catch
            {
            }
        }
        if (available <= 0)
            return;

        var modeChanged = await ExitPageWidthForManualSizingAsync();
        var autoFitTargets = BuildAutoFitTargets(targets, null);
        // Scale after scale keeps the proportions the columns had before the first: a column held at its minimum
        // by a narrow pane takes its share again when the pane widens. Any other change of width starts afresh.
        var sameAsLastScale = _scaleColumnsResult != null
                              && targets.All(c => _scaleColumnsResult.TryGetValue(c, out var w) && Math.Abs(GetColumnWidthPx(c) - w) < 0.5)
                              && targets.All(c => _scaleColumnsBasis!.ContainsKey(c));
        if (!sameAsLastScale)
            _scaleColumnsBasis = targets.ToDictionary(c => c, GetColumnWidthPx);
        var basis = targets.Select(c => _scaleColumnsBasis![c]).ToList();
        var changes = ColumnAutoFit.ComputeScaleToWidth(
            autoFitTargets, available, AutoFitMinWidth, AutoFitMaxWidth, double.PositiveInfinity, basis);
        if (changes.Count == 0 && !modeChanged)
        {
            _scaleColumnsResult = targets.ToDictionary(c => c, GetColumnWidthPx);
            return;
        }

        foreach (var change in changes)
        {
            var col = targets[change.Index];
            var old = change.OldWidth;
            var width = change.NewWidth;
            if (EventsRef?.ColumnResizing.HasDelegate == true)
            {
                var resizing = new ResizeEventArgs { Field = col.Field, OldWidth = old, NewWidth = width };
                await EventsRef.ColumnResizing.InvokeAsync(resizing);
                if (resizing.Cancel)
                    continue;
            }
            col.RuntimeWidth = width;
            RememberUserColumnWidth(col);
            if (EventsRef?.ColumnResized.HasDelegate == true)
                await EventsRef.ColumnResized.InvokeAsync(
                    new ResizeEventArgs { Field = col.Field, OldWidth = old, NewWidth = width });
        }
        _scaleColumnsResult = targets.ToDictionary(c => c, GetColumnWidthPx);

        await SaveGridSettingsAsync();
        await FireLayoutChangedAsync();
        await InvokeAsync(StateHasChanged);
    }

    // ScaleColumnsToWidthAsync: the widths whose proportions it keeps, and the widths it last gave.
    private Dictionary<GridColumn, double>? _scaleColumnsBasis;
    private Dictionary<GridColumn, double>? _scaleColumnsResult;

    private async Task HeaderMenuPrint()
    {
        CloseHeaderContextMenu();
        ResetPrintOptionsToDefaults();

        if (ShowPrintOptionsDialog)
        {
            _showPrintOptionsDialog = true;
            return;
        }

        await ExportToPdfAsync("grid-export.pdf", "", CreateCurrentPdfPrintOptions(), showCompletionStatus: false);
    }

    private async Task HeaderMenuOpenAttachments()
    {
        var field = _headerContextMenuField;
        CloseHeaderContextMenu();
        if (OnHeaderAttachmentsRequested.HasDelegate)
            await OnHeaderAttachmentsRequested.InvokeAsync(field);
    }

    private async Task HeaderMenuSaveAs()
    {
        CloseHeaderContextMenu();
        var title = ResolveExportTitle("Grid Export");
        var table = await BuildExportTableAsync(title);
        var result = GridExporter.Export(table, GridExportFormat.Xlsx);
        var saveResult = await GridExporter.SaveAsync(JsRuntime, result);
        await ShowExportResultAsync(table.Rows.Count, saveResult);
    }

    private void ResetPrintOptionsToDefaults()
    {
        _printOrientation = DefaultPrintOrientation;
        _printPageSize = DefaultPrintPageSize;
        _printColumnLayout = DefaultPrintColumnLayout;
        _printShowGridLines = DefaultPrintGridLines;
        _printZoomMode = DefaultPrintZoomMode;
        _printZoomPercent = ClampPrintZoomPercent(DefaultPrintZoomPercent);
    }

    private GridPdfPrintOptions CreateCurrentPdfPrintOptions() =>
        new()
        {
            Orientation = _printOrientation,
            PageSize = _printPageSize,
            ColumnLayout = _printColumnLayout,
            IncludeColumnHeaders = true,
            ShowGridLines = _printShowGridLines,
            ZoomMode = _printZoomMode,
            ZoomPercent = ClampPrintZoomPercent(_printZoomPercent)
        };

    private async Task PrintOptionsOk()
    {
        _printZoomPercent = ClampPrintZoomPercent(_printZoomPercent);
        _showPrintOptionsDialog = false;
        await ExportToPdfAsync("grid-export.pdf", "", CreateCurrentPdfPrintOptions(), showCompletionStatus: false);
    }

    private void PrintOptionsCancel()
    {
        _showPrintOptionsDialog = false;
    }

    private static int ClampPrintZoomPercent(int zoomPercent) =>
        Math.Clamp(zoomPercent, 25, 200);

    private void StartGroupChipDrag(string groupField)
    {
        _draggingGroupChipField = groupField;
        _draggingColumnField = null;
    }

    private void HandleGroupAreaDragOver(DragEventArgs e)
    {
        _dragOverGroupArea = true;
    }

    private void HandleGroupAreaDragLeave(DragEventArgs e)
    {
        _dragOverGroupArea = false;
    }

    private async Task HandleGroupAreaDrop(DragEventArgs e)
    {
        _dragOverGroupArea = false;

        if (!string.IsNullOrEmpty(_draggingColumnField))
        {
            var droppedCol = _draggingColumnField;
            var prevDepth = _groupDescriptors.Count;
            await AddGroup(droppedCol);
            if (_groupDescriptors.Count > prevDepth)
            {
                RecordGridDragGraph(
                    subKind: "GroupDrop",
                    sourceLabel: $"Column:{droppedCol}",
                    targetLabel: $"GroupBar (Level {_groupDescriptors.Count})",
                    groupLevels: _groupDescriptors.Count,
                    sourceField: droppedCol);
            }
            _draggingColumnField = null;
        }
        else if (!string.IsNullOrEmpty(_draggingGroupChipField))
        {
            // Re-ordering groups (simple: move to end)
            var existing = _groupDescriptors.FirstOrDefault(g => g.Field == _draggingGroupChipField);
            if (existing != null)
            {
                _groupDescriptors.Remove(existing);
                _groupDescriptors.Add(existing);
                RecordGridDragGraph(
                    subKind: "GroupChipReorder",
                    sourceLabel: $"GroupChip:{existing.Field}",
                    targetLabel: $"GroupBar (Level {_groupDescriptors.Count})",
                    groupLevels: _groupDescriptors.Count,
                    sourceField: existing.Field);
                await SaveGridSettingsAsync();
                await FireLayoutChangedAsync(changeKind: GridStateChangeKind.Grouping);
            }
            _draggingGroupChipField = null;
        }

        ClearHeaderDropIndicator();
    }

    private async Task AddGroup(string colField)
    {
        if (_groupDescriptors.Any(g => g.Field == colField))
            return;

        var col = VisibleColumns.FirstOrDefault(c => c.Field == colField);
        if (col == null || !col.AllowGrouping) return;

        if (EventsRef?.Grouping.HasDelegate == true)
        {
            var args = new GroupEventArgs { Field = colField };
            await EventsRef.Grouping.InvokeAsync(args);
            if (args.Cancel) return;
        }

        _groupDescriptors.Add(new GroupDescriptor
        {
            Field = colField,
            HeaderText = col.DisplayHeader
        });
        ResetToFirstPage();
        LogGridAction("Grouped", colField, col.DisplayHeader);

        if (EventsRef?.Grouped.HasDelegate == true)
            await EventsRef.Grouped.InvokeAsync(new GroupEventArgs { Field = colField });
        await SaveGridSettingsAsync();
        await FireLayoutChangedAsync(changeKind: GridStateChangeKind.Grouping);
    }

    private async Task RemoveGroup(string colField)
    {
        if (EventsRef?.Ungrouping.HasDelegate == true)
        {
            var args = new GroupEventArgs { Field = colField };
            await EventsRef.Ungrouping.InvokeAsync(args);
            if (args.Cancel) return;
        }

        _groupDescriptors.RemoveAll(g => g.Field == colField);
        ResetToFirstPage();
        LogGridAction("Ungrouped", colField);

        if (EventsRef?.Ungrouped.HasDelegate == true)
            await EventsRef.Ungrouped.InvokeAsync(new GroupEventArgs { Field = colField });
        await SaveGridSettingsAsync();
        await FireLayoutChangedAsync(changeKind: GridStateChangeKind.Grouping);
    }

    /// <summary>Returns the index (within <paramref name="visibleCols"/>) of the
    /// first column that has an <see cref="AggregateColumn"/> configured by any
    /// of <paramref name="headerAggRows"/>; -1 if none. Used to compute the
    /// shrunk colspan for the group label cell so the column-aligned aggregate
    /// cells can sit on the same row.</summary>
    private static int ComputeFirstHeaderAggregateColumnIndex(
        List<AggregateRow> headerAggRows, IReadOnlyList<GridColumn> visibleCols)
    {
        for (int i = 0; i < visibleCols.Count; i++)
        {
            var field = visibleCols[i].Field;
            foreach (var aggRow in headerAggRows)
            {
                if (aggRow.Columns.Any(a => a.Field == field))
                    return i;
            }
        }
        return -1;
    }

    /// <summary>Removes every active group descriptor — wired to the "Clear"
    /// button shown alongside the chips when at least one group is active.</summary>
    private async Task ClearAllGroupsAsync()
    {
        if (_groupDescriptors.Count == 0) return;
        // Snapshot first — RemoveGroup mutates the list during iteration.
        var fields = _groupDescriptors.Select(g => g.Field).ToList();
        foreach (var f in fields)
            await RemoveGroup(f);
    }

    private async Task FocusGroupHeaderAsync(GroupResult<TValue> group)
    {
        _focusedGroupPath = group.GroupPath;
        _focusedGroup = group;
        _selectedItems.Clear();
        _selectedCells.Clear();
        _activeCell = null;
        await NotifySelectionChangedAsync(GridSelectionChangeSource.Pointer);
        await FocusGridHostAsync();
    }

    private async Task ToggleGroupCollapse(GroupResult<TValue> group)
    {
        group.IsCollapsed = !group.IsCollapsed;
        if (group.IsCollapsed)
            _collapsedGroupPaths.Add(group.GroupPath);
        else
            _collapsedGroupPaths.Remove(group.GroupPath);

        // Once the user toggles any individual group, the global collapse-all /
        // expand-all flags must release — otherwise the next render's
        // ApplyGroupCollapseState call would force every group back to the
        // global state and the user's click would silently revert. Per-group
        // state from _collapsedGroupPaths takes over from here.
        _allGroupsCollapsed = false;
        _expandAllGroups = false;
        await NotifyGridStateChangedAsync(GridStateChangeKind.Expansion);

        if (!group.IsCollapsed && UsesProviderGrouping)
            await EnsureProviderGroupLoadedAsync(group);
    }

    private Task HandleGroupExpandKeyDownAsync(
        GroupResult<TValue> group,
        KeyboardEventArgs args) =>
        args.Key is "Enter" or " " or "Spacebar"
            ? ToggleGroupCollapse(group)
            : Task.CompletedTask;

    private void ApplyGroupCollapseState(IEnumerable<GroupResult<TValue>> groups, bool collapsed)
    {
        foreach (var group in groups)
        {
            group.IsCollapsed = collapsed;
            if (collapsed)
                _collapsedGroupPaths.Add(group.GroupPath);
            else
                _collapsedGroupPaths.Remove(group.GroupPath);

            if (group.SubGroups.Any())
                ApplyGroupCollapseState(group.SubGroups, collapsed);
        }
    }

    // ── Render Grouped Rows ──────────────────────────────────────────────

    private RenderFragment RenderGroupedRows(IEnumerable<GroupResult<TValue>> groups, int level) => builder =>
    {
        const int maxItemsPerGroup = 250;
        foreach (var group in groups)
        {
            RenderGroupHeaderRow(builder, group, level);

            if (!group.IsCollapsed)
            {
                // If this group has sub-groups, recurse
                if (group.SubGroups.Any())
                {
                    builder.AddContent(60, RenderGroupedRows(group.SubGroups, level + 1));
                }
                else
                {
                    // Render actual data rows with safety cap to avoid SignalR disconnects on unwindowed large datasets
                    var rowIdx = 0;
                    foreach (var item in group.Items)
                    {
                        if (rowIdx >= maxItemsPerGroup)
                        {
                            builder.OpenElement(70, "tr");
                            builder.AddAttribute(71, "class", "fx-group-overflow-hint");
                            builder.OpenElement(72, "td");
                            builder.AddAttribute(73, "colspan", Math.Max(1, TotalColumnCount));
                            builder.AddAttribute(74, "style", "text-align:center;padding:8px;font-style:italic;color:#6b7280;background:#f9fafb;font-size:12px;");
                            builder.AddContent(75, $"Showing first {maxItemsPerGroup:N0} of {group.Count:N0} records. Specify Height on GridControl to enable full virtual scrolling.");
                            builder.CloseElement();
                            builder.CloseElement();
                            break;
                        }
                        RenderGroupedItemRow(builder, item, rowIdx++);
                    }
                }

                RenderGroupFooterRows(builder, group);
            }
        }
    };

    /// <summary>The group-header &lt;tr&gt; (indents, expand icon, label, counts,
    /// caption / column-aligned aggregates). Extracted verbatim from
    /// RenderGroupedRows so the recursive and the WINDOWED grouped paths emit
    /// byte-identical markup.</summary>
    private void RenderGroupHeaderRow(RenderTreeBuilder builder, GroupResult<TValue> group, int level)
    {
            // Group header row
            var groupHeaderClass = string.Equals(_focusedGroupPath, group.GroupPath, StringComparison.Ordinal)
                ? "fx-group-header-row fx-group-header-focused"
                : "fx-group-header-row";
            builder.OpenElement(0, "tr");
            builder.AddAttribute(1, "class", groupHeaderClass);
            builder.AddAttribute(2, "onclick", EventCallback.Factory.Create(this, () => FocusGroupHeaderAsync(group)));
            builder.AddAttribute(3, "role", "row");
            builder.AddAttribute(4, "aria-expanded", group.IsCollapsed ? "false" : "true");
            if (FocusGroupHeaderOnContextMenu || ColumnMenuOnCells)
            {
                // The header is current before the first await, so a host handler further up the
                // bubbling path already reads it from GetCurrentGroup.
                builder.AddAttribute(5, "oncontextmenu", EventCallback.Factory.Create<MouseEventArgs>(this, args =>
                {
                    if (ColumnMenuOnCells && VisibleColumns.FirstOrDefault(c => !string.IsNullOrEmpty(c.Field)) is { } first)
                        OpenHeaderContextMenu(args, first.Field);
                    return FocusGroupHeaderOnContextMenu ? FocusGroupHeaderAsync(group) : Task.CompletedTask;
                }));
            }

            // Indent cells for nesting
            for (int i = 0; i < level; i++)
            {
                builder.OpenElement(10, "td");
                builder.AddAttribute(11, "class", "fx-cell fx-group-indent");
                builder.AddAttribute(12, "style", "width:32px;");
                builder.CloseElement();
            }

            // Expand/collapse + group header.
            // The label cell normally spans every remaining column (colspan = TotalColumnCount - level).
            // When ShowInGroupHeader aggregates are configured we SHRINK that colspan so the
            // aggregate <td>s emitted further down can sit on the same <tr> aligned with their
            // data columns. The label cell still covers everything to the LEFT of the first
            // aggregate column (indent + grouped placeholders + leading non-aggregate columns).
            var totalSpan = TotalColumnCount - level;
            var labelColspan = totalSpan;
            var headerAggForSpan = AggregateRows is { Count: > 0 }
                ? AggregateRows.Where(r => r.ShowInGroupHeader).ToList()
                : new List<AggregateRow>();
            if (headerAggForSpan.Count > 0 && group.Aggregates.Count > 0)
            {
                var visibleColsForSpan = GetRenderVisibleColumns();
                var firstAggIdx = ComputeFirstHeaderAggregateColumnIndex(headerAggForSpan, visibleColsForSpan);
                if (firstAggIdx >= 0)
                {
                    var nonAggSlots = totalSpan - visibleColsForSpan.Count + firstAggIdx;
                    if (nonAggSlots >= 1) labelColspan = nonAggSlots;
                }
            }
            builder.OpenElement(20, "td");
            builder.AddAttribute(21, "colspan", labelColspan);
            builder.AddAttribute(22, "class", "fx-cell fx-group-header-cell");
            builder.AddAttribute(23, "role", "gridcell");

            // Expand/collapse glyph. Three layers of customization:
            //   1. ExpandIconTemplate (RenderFragment<bool>) — caller-supplied,
            //      ultimate override (any markup, including <img>, font icons)
            //   2. CollapsedGlyph / ExpandedGlyph + ExpandIconStyle — string
            //      knobs to swap the glyph and/or its inline CSS
            //   3. GroupExpandIconStyle preset (PlusMinus / Triangle) — the
            //      built-in defaults if neither of the above is set
            //
            // Inline styles are used (vs external CSS class) because the icon
            // span is emitted via RenderTreeBuilder, where Blazor's
            // component-scoped CSS attribute is not reliably applied — inline
            // styles always win.

            if (ExpandIconTemplate != null)
            {
                // Caller takes full responsibility for markup and click handling.
                builder.AddContent(30, ExpandIconTemplate, !group.IsCollapsed);
            }
            else
            {
                var iconGlyph = group.IsCollapsed ? ResolveCollapsedGlyph() : ResolveExpandedGlyph();
                var iconStyleClass = GroupExpandIconStyle == GroupExpandIconStyle.PlusMinus
                    ? "fx-group-expand-icon-plusminus"
                    : "fx-group-expand-icon-triangle";
                var iconInlineStyle = ResolveExpandIconStyle();
                // Marks the preset glyphs, so a theme may redraw them without
                // overriding a caller's CollapsedGlyph / ExpandedGlyph / ExpandIconStyle.
                var builtInIconClass = UsesBuiltInGroupExpandIcon ? " fx-group-expand-icon-builtin" : "";

                builder.OpenElement(30, "span");
                builder.AddAttribute(31, "class", $"fx-group-expand-icon {iconStyleClass}{builtInIconClass} {(group.IsCollapsed ? "collapsed" : "expanded")}");
                if (!string.IsNullOrEmpty(iconInlineStyle))
                    builder.AddAttribute(32, "style", iconInlineStyle);
                builder.AddAttribute(34, "onclick", EventCallback.Factory.Create(this, () => ToggleGroupCollapse(group)));
                builder.AddEventStopPropagationAttribute(35, "onclick", true);
                builder.AddAttribute(37, "role", "button");
                builder.AddAttribute(38, "tabindex", 0);
                builder.AddAttribute(39, "aria-label", group.IsCollapsed ? "Expand group" : "Collapse group");
                builder.AddAttribute(44, "aria-expanded", group.IsCollapsed ? "false" : "true");
                builder.AddAttribute(45, "onkeydown", EventCallback.Factory.Create<KeyboardEventArgs>(this,
                    args => HandleGroupExpandKeyDownAsync(group, args)));
                builder.AddEventStopPropagationAttribute(47, "onkeydown", true);
                builder.AddContent(36, iconGlyph);
                builder.CloseElement();
            }

            // The grouped column's VALUE is rendered as a plain span, with an
            // optional inline color override when the consumer set
            // GroupedColumnColor (e.g. the app's brand blue). When that
            // parameter is empty (toolkit default) no color is applied — the
            // value inherits from the surrounding row text color.
            builder.OpenElement(40, "span");
            builder.AddAttribute(41, "class", "fx-group-header-value");
            if (!string.IsNullOrEmpty(GroupItemTextStyle))
                builder.AddAttribute(42, "style", GroupItemTextStyle);
            builder.AddContent(43, string.IsNullOrWhiteSpace(group.DisplayText) ? $"{group.Key}" : group.DisplayText);
            builder.CloseElement();

            builder.OpenElement(50, "span");
            builder.AddAttribute(51, "class", "fx-group-header-right");

            if (ShowGroupCount)
            {
                builder.OpenElement(52, "span");
                builder.AddAttribute(53, "class", "fx-group-count");
                builder.AddContent(54, $"({group.Count} items)");
                builder.CloseElement();
            }

            // Inline caption aggregates (e.g. "Sum: $1,234.56" next to group header)
            if (AggregateRows is { Count: > 0 } && group.Aggregates.Count > 0)
            {
                var captionRows = AggregateRows.Where(r => r.ShowInGroupCaption).ToList();
                foreach (var aggRow in captionRows)
                {
                    foreach (var aggCol in aggRow.Columns)
                    {
                        var key = $"{aggCol.Field}_{aggCol.Type}";
                        if (group.Aggregates.TryGetValue(key, out var val) && val != null)
                        {
                            builder.OpenElement(55, "span");
                            builder.AddAttribute(56, "class", "fx-group-caption-agg");
                            if (!string.IsNullOrEmpty(GroupTotalTextStyle))
                                builder.AddAttribute(57, "style", GroupTotalTextStyle);
                            builder.AddContent(58, FormatAggregateValue(aggCol, val, aggCol.GroupCaptionTemplate));
                            builder.CloseElement();
                        }
                    }
                }
            }

            builder.CloseElement(); // right container

            builder.CloseElement(); // td (label cell)

            // ── Inline column-aligned aggregates on the group header row ───
            // When any AggregateRow has ShowInGroupHeader=true, emit one <td>
            // per visible column from the first aggregate column onward —
            // all on the SAME <tr> as the group label. The label cell above
            // already used a SHRUNK colspan (computed below) so these cells
            // line up with their data columns. Cells without a configured
            // AggregateColumn stay empty.
            var headerAggRows = AggregateRows is { Count: > 0 }
                ? AggregateRows.Where(r => r.ShowInGroupHeader).ToList()
                : new List<AggregateRow>();
            if (headerAggRows.Count > 0 && group.Aggregates.Count > 0)
            {
                var visibleCols = GetRenderVisibleColumns();
                var firstAggIdx = ComputeFirstHeaderAggregateColumnIndex(headerAggRows, visibleCols);
                if (firstAggIdx >= 0)
                {
                    for (int ci = firstAggIdx; ci < visibleCols.Count; ci++)
                    {
                        var col = visibleCols[ci];
                        AggregateColumn? aggCol = null;
                        foreach (var aggRow in headerAggRows)
                        {
                            aggCol = aggRow.Columns.FirstOrDefault(a => a.Field == col.Field);
                            if (aggCol != null) break;
                        }

                        builder.OpenElement(155, "td");
                        builder.AddAttribute(156, "class", "fx-cell fx-group-header-aggregate-cell");
                        builder.AddAttribute(157, "style", CombineStyles(GetBlazorServerRenderCellStyle(col), GroupTotalTextStyle));
                        if (!string.IsNullOrEmpty(col.Field))
                            builder.AddAttribute(158, "data-field", col.Field);

                        if (aggCol != null)
                        {
                            var key = $"{aggCol.Field}_{aggCol.Type}";
                            if (group.Aggregates.TryGetValue(key, out var val) && val != null)
                            {
                                builder.OpenElement(159, "span");
                                builder.AddAttribute(160, "class", "fx-aggregate-value");
                                builder.AddContent(161, FormatAggregateValue(aggCol, val,
                                    aggCol.GroupCaptionTemplate ?? aggCol.GroupFooterTemplate));
                                builder.CloseElement();
                            }
                        }

                        builder.CloseElement(); // td
                    }
                }
            }

            builder.CloseElement(); // tr
    }

    /// <summary>One grouped data &lt;tr&gt; — extracted verbatim from the items
    /// loop of RenderGroupedRows (currentIdx = the row's index within its group,
    /// which drives alt-row striping and the ResolveRowIndex fallback).</summary>
    private void RenderGroupedItemRow(RenderTreeBuilder builder, TValue item, int currentIdx)
    {
                        var resolvedRowIdx = ResolveRowIndex(item, currentIdx);
                        if (_isEditing
                            && EditSettingsRef?.Mode == EditMode.Inline
                            && _editingRowIndex == resolvedRowIdx)
                        {
                            builder.AddContent(69, RenderEditRow());
                            return;
                        }

                        var isSelected = _selectedItems.Contains(item);
                        var isCellSelectedRow = IsCellSelectionRow(item, resolvedRowIdx);
                        var rowCssClass = GetRowCssClass(item, resolvedRowIdx);

                        builder.OpenElement(70, "tr");
                        builder.SetKey(GetRowRenderKey(item));
                        builder.AddAttribute(71, "class",
                            $"fx-row {(currentIdx % 2 == 1 && EnableAltRow ? "fx-alt-row" : "")} {(isSelected && HighlightSelectedRows ? "fx-selected" : "")} {(isCellSelectedRow && HighlightSelectedRows ? "fx-cell-row-selected" : "")} {(EnableHover ? "fx-hover" : "")} {rowCssClass}");
                        builder.AddAttribute(75, "role", "row");
                        builder.AddAttribute(76, "aria-rowindex", GetGridDataAriaRowIndex(resolvedRowIdx));
                        builder.AddAttribute(77, "aria-selected", isSelected ? "true" : "false");
                        var groupedRowHandlers = GetRowHandlers(item, resolvedRowIdx);
                        builder.AddAttribute(72, "onclick", groupedRowHandlers?.Click
                            ?? EventCallback.Factory.Create<MouseEventArgs>(this, e => HandleRowClick(item, resolvedRowIdx, e)));
                        builder.AddAttribute(78, "ondblclick", groupedRowHandlers?.DblClick
                            ?? EventCallback.Factory.Create(this, () => HandleRowDblClick(item, resolvedRowIdx)));
                        // Drag-select wiring — see HandleRowMouseDown /
                        // HandleRowMouseEnter for the protocol. Keep
                        // sequence numbers monotonic alongside 71/72/73.
                        builder.AddAttribute(74, "onmousedown", groupedRowHandlers?.MouseDown
                            ?? EventCallback.Factory.Create<MouseEventArgs>(NonRenderingEventReceiver.Instance, (Action<MouseEventArgs>)(e => HandleRowMouseDown(item, resolvedRowIdx, e))));
                        // Inline style as a belt-and-suspenders backstop —
                        // see flat path for the rationale. Wins any CSS
                        // specificity / isolation fight by spec.
                        var rowStyle = GetRowStyle(item, currentIdx, isSelected);
                        if (rowStyle.Length > 0)
                            builder.AddAttribute(73, "style", rowStyle);
                        // Conditional attributes last, in rising sequence order, so a row
                        // whose tooltip clears loses only its title in the diff.
                        var rowTooltip = GetRowTooltip(item, resolvedRowIdx);
                        if (rowTooltip != null)
                            builder.AddAttribute(79, "title", rowTooltip);

                        // Checkbox column
                        if (ShowCheckboxColumn)
                        {
                            builder.AddContent(80, RenderRowSelectionCheckboxCell(item, resolvedRowIdx));
                        }

                        // Master/detail expand column. Keep this ahead of the
                        // grouped placeholders so grouped rows use the same
                        // structural column order as colgroup/header/flat rows.
                        if (ShowDetailExpandColumn)
                        {
                            builder.OpenElement(89, "td");
                            builder.AddAttribute(90, "class", "fx-cell fx-detail-expand-cell");
                            builder.AddAttribute(91, "style", "width:36px; min-width:36px; text-align:center;");
                            builder.AddEventStopPropagationAttribute(92, "onclick", true);
                            builder.OpenElement(93, "button");
                            builder.AddAttribute(94, "type", "button");
                            builder.AddAttribute(95, "class", "fx-detail-expand-btn btn btn-sm btn-link p-0 text-decoration-none");
                            builder.AddAttribute(96, "style", "font-size:0.75rem; width:20px; height:20px; color:inherit;");
                            builder.AddAttribute(97, "onclick", EventCallback.Factory.Create(this, () => ToggleRowExpand(item)));
                            builder.AddAttribute(142, "aria-label", IsRowExpanded(item) ? "Collapse row details" : "Expand row details");
                            builder.AddAttribute(143, "aria-expanded", IsRowExpanded(item) ? "true" : "false");
                            builder.AddContent(98, IsRowExpanded(item) ? "▼" : "▶");
                            builder.CloseElement();
                            builder.CloseElement();
                        }

                        // Grouped column placeholders (align data columns when grouped columns are hidden)
                        if (AllowGrouping && HideGroupedColumns && GroupedLayoutColumns.Count > 0)
                        {
                            foreach (var gcol in GroupedLayoutColumns)
                            {
                                builder.OpenElement(99, "td");
                                builder.AddAttribute(99, "class", "fx-cell fx-group-indent");
                                builder.AddAttribute(99, "style", GetGroupedPlaceholderStyle(gcol));
                                builder.CloseElement();
                            }
                        }

                        // Data cells
                        var groupedVisibleColumns = GetRenderVisibleColumns();
                        // Same reused-delegate cache the flat path uses — see
                        // GetRowCellHandlers. Without it the grouped path emitted a
                        // SetEventHandler edit per cell per render.
                        var groupedCellHandlers = GetRowCellHandlers(item, groupedVisibleColumns.Count);
                        var colIdx = 0;
                        foreach (var col in groupedVisibleColumns)
                        {
                            var capturedColIdx = colIdx;
                            var capturedCol = col;
                            var capturedItemForEdit = item;
                            var groupedCellCtx = groupedCellHandlers?.Contexts[capturedColIdx];
                            if (groupedCellCtx != null)
                            {
                                groupedCellCtx.Item = item;
                                groupedCellCtx.RowIndexHint = resolvedRowIdx;
                                groupedCellCtx.ColIndex = capturedColIdx;
                                groupedCellCtx.Column = capturedCol;
                            }
                            var isBatchEditing = IsBatchEditing(item, col.Field);
                            var isBatchDropdownEditing = isBatchEditing && HasEditOptions(col, item);
                            var isTypeAheadPreview = IsTypeAheadPreviewCell(item, col);
                            var isCellSelected = _selectedCells.Contains((resolvedRowIdx, capturedColIdx));
                            var isActiveCell = _activeCell.HasValue
                                && _activeCell.Value.RowIndex == resolvedRowIdx
                                && _activeCell.Value.CellIndex == capturedColIdx;
                            var isPointerFillCell = IsPointerFillCell(resolvedRowIdx, capturedColIdx);
                            var showsEditableCue = GetBlazorServerEditableCue(capturedCol) && IsCellEditableForItem(item, capturedCol);
                            var editableClass = showsEditableCue ? " fx-cell-editable" : string.Empty;
                            var activeClass = isActiveCell
                                ? showsEditableCue ? " fx-cell-active fx-cell-active-editable" : " fx-cell-active"
                                : string.Empty;
                            var typeAheadClass = isTypeAheadPreview ? " fx-typeahead-preview-cell" : string.Empty;
                            var rowSelectionEditTargetClass = ShouldShowRowSelectionEditColumnCue(item, capturedCol)
                                ? " fx-row-selection-edit-target"
                                : string.Empty;
                            var cellClass = "fx-cell"
                                + (isCellSelected ? " fx-cell-selected" : string.Empty)
                                + (isPointerFillCell ? " fx-cell-pointer-selected" : string.Empty)
                                + (isBatchEditing ? " fx-batch-editing" : string.Empty)
                                + (isBatchDropdownEditing ? " fx-batch-dropdown-editing" : string.Empty)
                                + activeClass + editableClass + typeAheadClass + rowSelectionEditTargetClass;
                            builder.OpenElement(100, "td");
                            builder.AddAttribute(101, "class", cellClass);
                            builder.AddAttribute(118, "role", "gridcell");
                            builder.AddAttribute(119, "data-label", HeaderColumnDisplay(capturedCol));
                            builder.AddAttribute(121, "aria-colindex", GetColumnAriaIndex(capturedColIdx));
                            builder.AddAttribute(122, "id", GetGridCellDomId(resolvedRowIdx, capturedColIdx));
                            builder.AddAttribute(123, "data-fx-selectable", IsCellSelectable(item, capturedCol) ? null : "false");
                            // data-field exposes the bound field name as a CSS hook so
                            // consumers can colour / style specific columns from their
                            // own .razor.css (e.g. FPricingWorkSheet greens the
                            // Published* columns and blues the proposed-price set).
                            // Purely cosmetic — no behaviour changes hang off this.
                            if (!string.IsNullOrEmpty(capturedCol.Field))
                                builder.AddAttribute(106, "data-field", capturedCol.Field);
                            builder.AddAttribute(102, "style", GetBlazorServerRenderCellStyle(col));
                            builder.AddAttribute(107, "onmousedown", groupedCellHandlers != null
                                ? groupedCellHandlers.MouseDown[capturedColIdx]
                                : EventCallback.Factory.Create<MouseEventArgs>(NonRenderingEventReceiver.Instance, e => HandleCellMouseDown(item, resolvedRowIdx, capturedColIdx, e)));
                            builder.AddEventStopPropagationAttribute(108, "onmousedown", true);
                            builder.AddAttribute(111, "oncontextmenu", groupedCellHandlers != null
                                ? groupedCellHandlers.ContextMenu[capturedColIdx]
                                : EventCallback.Factory.Create<MouseEventArgs>(this, e => HandleCellContextMenu(item, resolvedRowIdx, capturedColIdx, e)));
                            if (EnableCellContextMenu)
                            {
                                builder.AddEventPreventDefaultAttribute(116, "oncontextmenu", true);
                                builder.AddEventStopPropagationAttribute(117, "oncontextmenu", true);
                            }

                            if (ShouldHandleCellDoubleClick(capturedCol))
                            {
                                builder.AddAttribute(104, "ondblclick", groupedCellHandlers != null
                                    ? groupedCellHandlers.DblClick[capturedColIdx]
                                    : EventCallback.Factory.Create<MouseEventArgs>(this, e => HandleCellDblClick(capturedItemForEdit, resolvedRowIdx, capturedCol, e)));
                                builder.AddEventStopPropagationAttribute(110, "ondblclick", true);
                            }
                            builder.AddAttribute(103, "onclick", groupedCellHandlers != null
                                ? groupedCellHandlers.Click[capturedColIdx]
                                : EventCallback.Factory.Create<MouseEventArgs>(this, args => HandleCellClick(item, resolvedRowIdx, capturedColIdx, args)));
                            builder.AddEventStopPropagationAttribute(105, "onclick", true);

                            if (isBatchEditing)
                            {
                                RenderBatchEditor(builder, 145, capturedItemForEdit, resolvedRowIdx, capturedCol);
                            }
                            else if (isTypeAheadPreview)
                            {
                                builder.OpenElement(153, "span");
                                builder.AddAttribute(154, "class", "fx-typeahead-preview-value");
                                builder.AddContent(155, _typeAheadBuffer);
                                builder.CloseElement();
                            }
                            else if (col.Commands is { Count: > 0 })
                            {
                                foreach (var cmd in col.Commands)
                                {
                                    var cmdType = cmd.Type;
                                    var capturedItem = item;
                                    var capturedIdx = currentIdx;
                                    builder.OpenElement(110, "button");
                                    builder.AddAttribute(111, "class", $"fx-cmd-btn fx-cmd-{cmdType.ToLower()}");
                                    builder.AddAttribute(112, "onclick", EventCallback.Factory.Create(this, () => HandleCommand(cmdType, capturedItem, capturedIdx)));
                                    builder.AddEventStopPropagationAttribute(114, "onclick", true);
                                    builder.AddEventStopPropagationAttribute(115, "onmousedown", true);
                                    builder.AddContent(113, cmdType);
                                    builder.CloseElement();
                                }
                            }
                            else if (col.EffectiveTemplate != null)
                            {
                                builder.AddContent(120, col.EffectiveTemplate((object)item!));
                            }
                            else if (col.Type == ColumnType.CheckBox)
                            {
                                if (!TryGetCheckboxDisplayValue(item, col.Field, out var checkedValue))
                                {
                                    RenderDisplayCellContent(builder, 130, item, col, isActiveCell, groupedCellHandlers?.ActionClick[capturedColIdx]);
                                    builder.CloseElement();
                                    colIdx++;
                                    continue;
                                }

                                // VB6 flexDTBoolean cell: a togglable checkbox when the
                                // column is editable (disabled only for read-only columns).
                                // Toggling writes the bound bool and raises OnCellSave so
                                // the host persists + marks dirty (VB6 AfterEdit).
                                var cbItem = item;
                                var cbCol = capturedCol;
                                builder.OpenComponent<CheckBoxControl>(130);
                                builder.AddAttribute(131, "Disabled", !CanToggleCheckboxColumn(cbCol) || !IsCellEditableForItem(cbItem, cbCol));
                                builder.AddAttribute(132, "Checked", checkedValue);
                                builder.AddAttribute(133, "TabIndex", CanToggleCheckboxColumn(cbCol) ? 0 : -1);
                                if (CanToggleCheckboxColumn(cbCol))
                                {
                                    builder.AddAttribute(134, "CheckedChanged", groupedCellHandlers != null
                                        ? groupedCellHandlers.CheckToggle[capturedColIdx]
                                        : EventCallback.Factory.Create<bool>(this,
                                            value => HandleCheckboxToggle(cbItem, cbCol, value)));
                                    builder.AddAttribute(135, "OnMouseDown", groupedCellHandlers != null
                                        ? groupedCellHandlers.CheckMouseDown[capturedColIdx]
                                        : EventCallback.Factory.Create<MouseEventArgs>(this,
                                            e => HandleCheckboxMouseDown(cbItem, resolvedRowIdx, capturedColIdx, e)));
                                    builder.AddAttribute(136, "OnFocus", groupedCellHandlers != null
                                        ? groupedCellHandlers.CheckFocus[capturedColIdx]
                                        : EventCallback.Factory.Create<FocusEventArgs>(this,
                                            _ => ActivateCheckboxCellAsync(cbItem, resolvedRowIdx, capturedColIdx, false)));
                                    builder.AddAttribute(137, "OnKeyDown", groupedCellHandlers != null
                                        ? groupedCellHandlers.CheckKeyDown[capturedColIdx]
                                        : EventCallback.Factory.Create<KeyboardEventArgs>(this,
                                            e => HandleCheckboxKeyDown(cbItem, resolvedRowIdx, capturedColIdx, cbCol, e)));
                                    builder.AddAttribute(138, "StopClickPropagation", true);
                                    builder.AddAttribute(139, "StopMouseDownPropagation", true);
                                    builder.AddAttribute(140, "StopKeyDownPropagation", true);
                                    builder.AddAttribute(141, "PreventKeyDownDefault", true);
                                }
                                builder.CloseComponent();
                            }
                            else
                            {
                                RenderDisplayCellContent(builder, 140, item, col, isActiveCell);
                            }

                            builder.CloseElement(); // td
                            colIdx++;
                        }

                        builder.CloseElement(); // tr

                        // Detail rows are siblings of their grouped data row,
                        // exactly like the flat path. Grouped row windowing is
                        // disabled whenever a DetailTemplate is present, so no
                        // count-based spacer can accidentally omit this row.
                        if (HasDetailTemplate && IsRowExpanded(item))
                        {
                            builder.OpenElement(300, "tr");
                            builder.SetKey((GetRowRenderKey(item), "group-detail"));
                            builder.AddAttribute(301, "class", "fx-detail-row");
                            builder.AddAttribute(306, "role", "row");
                            builder.OpenElement(302, "td");
                            builder.AddAttribute(303, "colspan", Math.Max(1, TotalColumnCount));
                            builder.AddAttribute(304, "class", "fx-detail-cell p-2 bg-light border-bottom");
                            builder.AddAttribute(307, "role", "gridcell");
                            builder.AddContent(305, DetailTemplate!(item));
                            builder.CloseElement();
                            builder.CloseElement();
                        }
    }

    /// <summary>The group's footer aggregate row(s), when configured — extracted
    /// verbatim from RenderGroupedRows.</summary>
    private void RenderGroupFooterRows(RenderTreeBuilder builder, GroupResult<TValue> group)
    {
                // ── Group Footer (aggregate totals for this group) ──
                if (AggregateRows is { Count: > 0 } && group.Aggregates.Count > 0)
                {
                    var footerRows = AggregateRows.Where(r => r.ShowInGroupFooter).ToList();
                    foreach (var aggRow in footerRows)
                    {
                        builder.OpenElement(200, "tr");
                        builder.AddAttribute(201, "class", "fx-group-footer-row");

                        // Structural cells follow the same order and widths as
                        // the header and grouped data rows.
                        if (ShowRowReorderColumn)
                        {
                            builder.OpenElement(202, "td");
                            builder.AddAttribute(203, "class", "fx-cell fx-row-reorder-cell disabled");
                            builder.AddAttribute(204, "style", RowReorderColumnStyle);
                            builder.CloseElement();
                        }
                        if (ShowRowSelectorHandleColumn)
                        {
                            builder.OpenElement(205, "td");
                            builder.AddAttribute(206, "class", "fx-cell fx-row-selector-cell");
                            builder.AddAttribute(207, "style", RowSelectorHandleColumnStyle);
                            builder.CloseElement();
                        }
                        if (ShowCheckboxColumn)
                        {
                            builder.OpenElement(208, "td");
                            builder.AddAttribute(209, "class", "fx-cell fx-checkbox-cell");
                            builder.AddAttribute(210, "style", "width:50px;");
                            builder.CloseElement();
                        }
                        if (ShowDetailExpandColumn)
                        {
                            builder.OpenElement(211, "td");
                            builder.AddAttribute(212, "class", "fx-cell fx-detail-expand-cell");
                            builder.AddAttribute(213, "style", "width:36px; min-width:36px;");
                            builder.CloseElement();
                        }
                        foreach (var groupedColumn in GroupedLayoutColumns)
                        {
                            builder.OpenElement(214, "td");
                            builder.AddAttribute(215, "class", "fx-cell fx-group-indent");
                            builder.AddAttribute(216, "style", GetGroupedPlaceholderStyle(groupedColumn));
                            builder.CloseElement();
                        }

                        // Render aggregate cells aligned with columns
                        foreach (var col in GetRenderVisibleColumns())
                        {
                            var aggCol = aggRow.Columns.FirstOrDefault(a => a.Field == col.Field);
                            builder.OpenElement(220, "td");
                            builder.AddAttribute(221, "class", "fx-cell fx-aggregate-cell");
                            builder.AddAttribute(222, "style", CombineStyles(GetBlazorServerRenderCellStyle(col), GroupTotalTextStyle));

                            if (aggCol != null)
                            {
                                var key = $"{aggCol.Field}_{aggCol.Type}";
                                group.Aggregates.TryGetValue(key, out var val);
                                builder.OpenElement(230, "span");
                                builder.AddAttribute(231, "class", "fx-aggregate-value");
                                builder.AddContent(232, FormatAggregateValue(aggCol, val, aggCol.GroupFooterTemplate));
                                builder.CloseElement();
                            }

                            builder.CloseElement(); // td
                        }

                        builder.CloseElement(); // tr
                    }
                }
    }


    // ── Render Data Cells (flat mode) ────────────────────────────────────

    private RenderFragment RenderDataCells(TValue item, int rowIndex, Func<GridColumn, GridColumn> transform) => builder =>
    {
        var resolvedRowIndex = ResolveRowIndex(item, rowIndex);
        var columnLayout = GetColumnVirtualizationRenderLayout();
        var visibleColumns = columnLayout.Columns;
        // Reused delegate instances for this row's cells — see the comment on
        // GetRowCellHandlers. Null for value-type TValue (falls back to inline
        // lambdas, which is the old, diff-churning behaviour).
        var cellHandlers = GetRowCellHandlers(item, visibleColumns.Count);
        foreach (var columnSlot in columnLayout.Slots)
        {
            if (columnSlot.IsSpacer)
            {
                builder.OpenElement(0, "td");
                builder.AddAttribute(1, "class", "fx-cell fx-column-window-spacer");
                builder.AddAttribute(2, "aria-hidden", "true");
                builder.AddAttribute(3, "style", ColumnVirtualizationSpacerStyle(columnSlot.WidthPx));
                builder.CloseElement();
                continue;
            }

            var col = columnSlot.Column!;
            var colIdx = columnSlot.ColumnIndex;
            var capturedCol = col;
            var capturedColIdx = colIdx;
            // Refresh this cell's context box BEFORE the callbacks are emitted:
            // the cached delegates read these values at invoke time.
            var cellCtx = cellHandlers?.Contexts[capturedColIdx];
            if (cellCtx != null)
            {
                cellCtx.Item = item;
                cellCtx.RowIndexHint = resolvedRowIndex;
                cellCtx.ColIndex = capturedColIdx;
                cellCtx.Column = capturedCol;
            }
            var isLastDataCell = colIdx == visibleColumns.Count - 1;
            var isBatchEditing = IsBatchEditing(item, col.Field);
            var isBatchDropdownEditing = isBatchEditing && HasEditOptions(capturedCol, item);
            var isTypeAheadPreview = IsTypeAheadPreviewCell(item, col);

            builder.OpenElement(0, "td");
            var isCellSelected = _selectedCells.Contains((resolvedRowIndex, colIdx));
            var isActiveCell = _activeCell.HasValue
                && _activeCell.Value.RowIndex == resolvedRowIndex
                && _activeCell.Value.CellIndex == colIdx;
            var isPointerFillCell = IsPointerFillCell(resolvedRowIndex, colIdx);
            var showsEditableCue = GetBlazorServerEditableCue(capturedCol) && IsCellEditableForItem(item, capturedCol);
            var editableClass = showsEditableCue ? " fx-cell-editable" : string.Empty;
            var activeClass = isActiveCell
                ? showsEditableCue ? " fx-cell-active fx-cell-active-editable" : " fx-cell-active"
                : string.Empty;
            var typeAheadClass = isTypeAheadPreview ? " fx-typeahead-preview-cell" : string.Empty;
            var rowSelectionEditTargetClass = ShouldShowRowSelectionEditColumnCue(item, capturedCol)
                ? " fx-row-selection-edit-target"
                : string.Empty;
            var cellClass = "fx-cell"
                + (isCellSelected ? " fx-cell-selected" : string.Empty)
                + (isPointerFillCell ? " fx-cell-pointer-selected" : string.Empty)
                + (isBatchEditing ? " fx-batch-editing" : string.Empty)
                + (isBatchDropdownEditing ? " fx-batch-dropdown-editing" : string.Empty)
                + activeClass + editableClass + typeAheadClass + rowSelectionEditTargetClass;
            builder.AddAttribute(1, "class", cellClass);
            builder.AddAttribute(18, "role", "gridcell");
            builder.AddAttribute(19, "data-label", HeaderColumnDisplay(capturedCol));
            builder.AddAttribute(21, "aria-colindex", GetColumnAriaIndex(capturedColIdx));
            builder.AddAttribute(22, "id", GetGridCellDomId(resolvedRowIndex, capturedColIdx));
            builder.AddAttribute(23, "data-fx-selectable", IsCellSelectable(item, capturedCol) ? null : "false");
            // data-field CSS hook — see same comment on the row-render path above.
            if (!string.IsNullOrEmpty(capturedCol.Field))
                builder.AddAttribute(7, "data-field", capturedCol.Field);
            builder.AddAttribute(2, "style", GetBlazorServerRenderCellStyle(col));
            builder.AddAttribute(8, "onmousedown", cellHandlers != null
                ? cellHandlers.MouseDown[capturedColIdx]
                : EventCallback.Factory.Create<MouseEventArgs>(NonRenderingEventReceiver.Instance, e => HandleCellMouseDown(item, resolvedRowIndex, capturedColIdx, e)));
            builder.AddEventStopPropagationAttribute(9, "onmousedown", true);
            builder.AddAttribute(12, "oncontextmenu", cellHandlers != null
                ? cellHandlers.ContextMenu[capturedColIdx]
                : EventCallback.Factory.Create<MouseEventArgs>(this, e => HandleCellContextMenu(item, resolvedRowIndex, capturedColIdx, e)));
            if (EnableCellContextMenu)
            {
                builder.AddEventPreventDefaultAttribute(16, "oncontextmenu", true);
                builder.AddEventStopPropagationAttribute(17, "oncontextmenu", true);
            }
            if (col.ClipMode == ClipMode.EllipsisWithTooltip)
                builder.AddAttribute(3, "title", GetBlazorServerRenderDisplayValue(item, col));

            if (ShouldHandleCellDoubleClick(capturedCol))
            {
                builder.AddAttribute(4, "ondblclick", cellHandlers != null
                    ? cellHandlers.DblClick[capturedColIdx]
                    : EventCallback.Factory.Create<MouseEventArgs>(this, e => HandleCellDblClick(item, resolvedRowIndex, capturedCol, e)));
                builder.AddEventStopPropagationAttribute(11, "ondblclick", true);
            }
            builder.AddAttribute(5, "onclick", cellHandlers != null
                ? cellHandlers.Click[capturedColIdx]
                : EventCallback.Factory.Create<MouseEventArgs>(this, args => HandleCellClick(item, resolvedRowIndex, capturedColIdx, args)));
            builder.AddEventStopPropagationAttribute(6, "onclick", true);

            if (isBatchEditing)
            {
                RenderBatchEditor(builder, 45, item, resolvedRowIndex, capturedCol);
            }
            else if (isTypeAheadPreview)
            {
                builder.OpenElement(53, "span");
                builder.AddAttribute(54, "class", "fx-typeahead-preview-value");
                builder.AddContent(55, _typeAheadBuffer);
                builder.CloseElement();
            }
            else if (col.Commands is { Count: > 0 })
            {
                foreach (var cmd in col.Commands)
                {
                    var cmdType = cmd.Type;
                    var capturedItem = item;
                    builder.OpenElement(10, "button");
                    builder.AddAttribute(11, "class", $"fx-cmd-btn fx-cmd-{cmdType.ToLower()}");
                    builder.AddAttribute(12, "onclick", EventCallback.Factory.Create(this, () => HandleCommand(cmdType, capturedItem, 0)));
                    builder.AddEventStopPropagationAttribute(14, "onclick", true);
                    builder.AddEventStopPropagationAttribute(15, "onmousedown", true);
                    builder.AddContent(13, cmdType);
                    builder.CloseElement();
                }
            }
            else if (col.EffectiveTemplate != null)
            {
                builder.AddContent(20, col.EffectiveTemplate((object)item!));
            }
            else if (col.Type == ColumnType.CheckBox)
            {
                if (!TryGetCheckboxDisplayValue(item, col.Field, out var checkedValue))
                {
                    RenderDisplayCellContent(builder, 30, item, col, isActiveCell, cellHandlers?.ActionClick[capturedColIdx]);
                    builder.CloseElement();
                    continue;
                }

                // VB6 flexDTBoolean cell: togglable when editable, disabled when
                // read-only. Toggle writes the bound bool + raises OnCellSave.
                var cbItem = item;
                var cbCol = col;
                builder.OpenComponent<CheckBoxControl>(30);
                builder.AddAttribute(31, "Disabled", !CanToggleCheckboxColumn(cbCol) || !IsCellEditableForItem(cbItem, cbCol));
                builder.AddAttribute(32, "Checked", checkedValue);
                builder.AddAttribute(33, "TabIndex", CanToggleCheckboxColumn(cbCol) ? 0 : -1);
                if (CanToggleCheckboxColumn(cbCol))
                {
                    builder.AddAttribute(34, "CheckedChanged", cellHandlers != null
                        ? cellHandlers.CheckToggle[capturedColIdx]
                        : EventCallback.Factory.Create<bool>(this,
                            value => HandleCheckboxToggle(cbItem, cbCol, value)));
                    builder.AddAttribute(35, "OnMouseDown", cellHandlers != null
                        ? cellHandlers.CheckMouseDown[capturedColIdx]
                        : EventCallback.Factory.Create<MouseEventArgs>(this,
                            e => HandleCheckboxMouseDown(cbItem, resolvedRowIndex, capturedColIdx, e)));
                    builder.AddAttribute(36, "OnFocus", cellHandlers != null
                        ? cellHandlers.CheckFocus[capturedColIdx]
                        : EventCallback.Factory.Create<FocusEventArgs>(this,
                            _ => ActivateCheckboxCellAsync(cbItem, resolvedRowIndex, capturedColIdx, false)));
                    builder.AddAttribute(37, "OnKeyDown", cellHandlers != null
                        ? cellHandlers.CheckKeyDown[capturedColIdx]
                        : EventCallback.Factory.Create<KeyboardEventArgs>(this,
                            e => HandleCheckboxKeyDown(cbItem, resolvedRowIndex, capturedColIdx, cbCol, e)));
                    builder.AddAttribute(38, "StopClickPropagation", true);
                    builder.AddAttribute(39, "StopMouseDownPropagation", true);
                    builder.AddAttribute(40, "StopKeyDownPropagation", true);
                    builder.AddAttribute(41, "PreventKeyDownDefault", true);
                }
                builder.CloseComponent();
            }
            else
            {
                RenderDisplayCellContent(builder, 40, item, col, isActiveCell, cellHandlers?.ActionClick[capturedColIdx]);
            }

            if (AllowRowResizing && isLastDataCell)
            {
                builder.OpenElement(900, "span");
                builder.AddAttribute(901, "class", "fx-row-resize-handle");
                builder.AddAttribute(902, "title", "Resize row");
                builder.AddAttribute(903, "onmousedown", EventCallback.Factory.Create<MouseEventArgs>(this, e => StartRowResize(item, resolvedRowIndex, e)));
                builder.AddEventStopPropagationAttribute(904, "onmousedown", true);
                builder.AddEventPreventDefaultAttribute(905, "onmousedown", true);
                builder.CloseElement();
            }

            builder.CloseElement(); // td
        }
    };

    private RenderFragment RenderRowSelectorHandleCell(TValue item, int rowIndex) => builder =>
    {
        var isSelected = _selectedItems.Contains(item);
        var isEmphasized = IsRowSelectorHandleEmphasized(item);
        var canShowHandle = CanShowRowSelectorHandle(item);
        var cellClass = "fx-cell fx-row-selector-cell"
            + (RowSelectorHandleShape == GridRowSelectorHandleShape.Flat ? " fx-row-selector-cell-flat" : string.Empty)
            + (isSelected ? " fx-row-selector-selected" : string.Empty)
            + (isEmphasized ? " fx-row-selector-emphasis" : string.Empty);

        builder.OpenElement(0, "td");
        builder.AddAttribute(1, "class", cellClass);
        builder.AddAttribute(2, "style", RowSelectorHandleColumnStyle);

        if (canShowHandle && RowSelectorHandleShape == GridRowSelectorHandleShape.Flat)
        {
            // Passive strip — the td's own class/style carry the look; no
            // interactive handle is rendered.
        }
        else if (canShowHandle)
        {
            builder.OpenElement(3, "button");
            builder.AddAttribute(4, "type", "button");
            builder.AddAttribute(5, "class", $"fx-row-selector-handle fx-row-selector-handle-{RowSelectorHandleShapeClass}");
            builder.AddAttribute(6, "title", "Select row");
            builder.AddAttribute(7, "aria-label", "Select row");
            builder.AddAttribute(8, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, e => HandleRowSelectorHandleClick(item, rowIndex, e)));
            builder.AddAttribute(15, "style", GetRowSelectorHandleStyle(isSelected, isEmphasized));
            builder.AddEventStopPropagationAttribute(9, "onclick", true);
            builder.AddAttribute(10, "onmousedown", EventCallback.Factory.Create<MouseEventArgs>(this, (MouseEventArgs _) => { }));
            builder.AddEventStopPropagationAttribute(11, "onmousedown", true);
            builder.AddEventPreventDefaultAttribute(12, "onmousedown", true);
            builder.OpenElement(13, "span");
            builder.AddAttribute(14, "class", "fx-row-selector-handle-mark");
            builder.AddAttribute(16, "style", GetRowSelectorHandleMarkStyle(isSelected));
            builder.CloseElement();
            builder.CloseElement();
        }

        builder.CloseElement();
    };

    // ══════════════════════════════════════════════════════════════════════
    // ── COLUMN RESIZE ────────────────────────────────────────────────────
    // ══════════════════════════════════════════════════════════════════════

    private async Task StartResize(GridColumn col, MouseEventArgs e)
    {
        if (e.Button != 0 || !AllowResizing || !col.AllowResizing)
            return;

        _suppressHeaderClickAfterGripPress = true;
        _gripAutoFitHandled = false;
        _columnResizeDragged = false;
        if (_gripClicks.Register(col.Field, DateTime.UtcNow, e.Detail) && AllowColumnAutoFit)
        {
            _gripAutoFitHandled = true;
            _resizingCol = null;
            await UnregisterGridResizeCaptureAsync();
            var modeChanged = await ExitPageWidthForManualSizingAsync();
            await AutoFitCoreAsync(new List<GridColumn> { col }, persist: true, forceStateRender: modeChanged);
            return;
        }

        _resizingCol = col;
        _resizeStartX = e.ClientX;

        // Parse starting width
        if (col.RuntimeWidth.HasValue)
            _resizeStartWidth = col.RuntimeWidth.Value;
        else if (!string.IsNullOrEmpty(col.Width))
        {
            var w = col.Width.Replace("px", "").Replace("%", "").Trim();
            if (double.TryParse(w, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                _resizeStartWidth = parsed;
            else
                _resizeStartWidth = 150;
        }
        else
            _resizeStartWidth = 150;

        await RegisterGridResizeCaptureAsync(e.ClientX, e.ClientY);
    }

    private async Task HandleResizeMove(MouseEventArgs e)
        => await HandleResizeMove(e.ClientX);

    private async Task HandleResizeMove(double clientX)
    {
        var col = _resizingCol;
        if (col == null) return;

        var delta = clientX - _resizeStartX;
        if (!_columnResizeDragged && Math.Abs(delta) <= GripJitterPx)
            return;
        if (!_columnResizeDragged && IsPageWidth)
            await ExitPageWidthForManualSizingAsync();
        _columnResizeDragged = true;
        var newWidth = Math.Max(40, _resizeStartWidth + delta);

        // A deliberate drag is not half of a double-click — stop the next mousedown
        // on this grip from being read as one.
        if (Math.Abs(delta) > GripJitterPx)
            _gripClicks.Reset();

        if (EventsRef?.ColumnResizing.HasDelegate == true)
        {
            var args = new ResizeEventArgs
            {
                Field = col.Field,
                OldWidth = col.RuntimeWidth ?? _resizeStartWidth,
                NewWidth = newWidth
            };
            await EventsRef.ColumnResizing.InvokeAsync(args);
            // The release can be handled while the host decides; the drag is over then.
            if (args.Cancel || _resizingCol != col) return;
        }

        col.RuntimeWidth = newWidth;
    }

    private async Task EndResize(MouseEventArgs e)
        => await EndResize();

    private async Task EndResize()
    {
        var col = _resizingCol;
        _resizingCol = null;
        // Started before the host callbacks, so a press made while they run registers
        // its own capture.
        var unregister = UnregisterGridResizeCaptureAsync();

        // A press that only jittered is not a resize. Bail before the events fire:
        // the clicks of a DOUBLE-click land here, and persisting a 1px tremor makes
        // hosts that re-key their columns rebuild the header mid-gesture.
        var settled = col?.RuntimeWidth ?? _resizeStartWidth;
        if (col == null || Math.Abs(settled - _resizeStartWidth) <= GripJitterPx)
        {
            if (col != null && _columnResizeDragged)
                col.RuntimeWidth = _resizeStartWidth > 0 ? _resizeStartWidth : col.RuntimeWidth;
            await unregister;
            return;
        }

        RememberUserColumnWidth(col);
        LogGridAction("ColumnResized", $"{col.Field}={Math.Round(settled)}px", $"From {Math.Round(_resizeStartWidth)}px");
        if (EventsRef?.ColumnResized.HasDelegate == true)
        {
            await EventsRef.ColumnResized.InvokeAsync(new ResizeEventArgs
            {
                Field = col.Field,
                OldWidth = _resizeStartWidth,
                NewWidth = settled
            });
        }
        await SaveGridSettingsAsync();
        await FireLayoutChangedAsync();
        await unregister;
    }

    private async Task StartRowResize(TValue item, int resolvedRowIndex, MouseEventArgs e)
    {
        if (!AllowRowResizing)
            return;

        _resizingRowItem = item;
        _resizingRowIndex = resolvedRowIndex;
        _rowResizeStartY = e.ClientY;
        _rowResizeStartHeight = GetEffectiveRowHeight(item, resolvedRowIndex)
            ?? Math.Max(MinRowHeight, RowHeight > 0 ? RowHeight : 24);
        await RegisterGridResizeCaptureAsync(e.ClientX, e.ClientY);
    }

    private async Task HandleGridResizeMove(MouseEventArgs e)
    {
        if (_resizingCol != null)
        {
            await HandleResizeMove(e.ClientX);
            return;
        }

        if (_resizingRowIndex >= 0)
            await HandleRowResizeMove(e.ClientY);
    }

    private async Task EndGridResize(MouseEventArgs e)
    {
        if (_resizingCol != null)
        {
            await EndResize();
            return;
        }

        if (_resizingRowIndex >= 0)
            await EndRowResize();
    }

    private async Task HandleRowResizeMove(MouseEventArgs e)
        => await HandleRowResizeMove(e.ClientY);

    private async Task HandleRowResizeMove(double clientY)
    {
        if (_resizingRowIndex < 0)
            return;

        var delta = clientY - _rowResizeStartY;
        var newHeight = Math.Max(MinRowHeight, _rowResizeStartHeight + delta);

        if (EventsRef?.RowResizing.HasDelegate == true || RowResizing.HasDelegate)
        {
            var args = new RowResizeEventArgs<TValue>
            {
                Data = _resizingRowItem,
                RowIndex = _resizingRowIndex,
                OldHeight = _rowResizeStartHeight,
                NewHeight = newHeight
            };
            if (EventsRef?.RowResizing.HasDelegate == true)
                await EventsRef.RowResizing.InvokeAsync(args);
            if (args.Cancel)
                return;

            if (RowResizing.HasDelegate)
                await RowResizing.InvokeAsync(args);
            if (args.Cancel)
                return;

            newHeight = Math.Max(MinRowHeight, args.NewHeight);
        }

        _runtimeRowHeights[_resizingRowIndex] = newHeight;
    }

    private async Task EndRowResize(MouseEventArgs e)
        => await EndRowResize();

    private async Task EndRowResize()
    {
        if (_resizingRowIndex >= 0 && (EventsRef?.RowResized.HasDelegate == true || RowResized.HasDelegate))
        {
            _runtimeRowHeights.TryGetValue(_resizingRowIndex, out var runtimeHeight);
            var args = new RowResizeEventArgs<TValue>
            {
                Data = _resizingRowItem,
                RowIndex = _resizingRowIndex,
                OldHeight = _rowResizeStartHeight,
                NewHeight = runtimeHeight <= 0 ? _rowResizeStartHeight : runtimeHeight
            };

            if (EventsRef?.RowResized.HasDelegate == true)
                await EventsRef.RowResized.InvokeAsync(args);
            if (RowResized.HasDelegate)
                await RowResized.InvokeAsync(args);
        }

        _resizingRowItem = default;
        _resizingRowIndex = -1;
        _rowResizeStartY = 0;
        _rowResizeStartHeight = 0;
        await SaveGridSettingsAsync();
        await FireLayoutChangedAsync();
        await UnregisterGridResizeCaptureAsync();
    }

    private async Task RegisterGridResizeCaptureAsync(double clientX, double clientY)
    {
        if (_gridResizeCaptureRegistered)
            return;

        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
            _gridDotNetRef ??= DotNetObjectReference.Create(this);
            await _gridJsModule.InvokeVoidAsync("registerGridResizeCapture", _gridHostElement, _gridDotNetRef, clientX, clientY);
            _gridResizeCaptureRegistered = true;
        }
        catch (Exception)
        {
            // The Blazor overlay still captures ordinary in-grid resize movement.
        }

        // Over a slow link the press can end before the capture attaches. Its teardown then
        // found nothing to remove, and a capture with no press behind it would send every
        // later mousemove to the server until the next mouseup.
        if (_gridResizeCaptureRegistered && _resizingCol == null && _resizingRowIndex < 0)
            await UnregisterGridResizeCaptureAsync();
    }

    private async Task UnregisterGridResizeCaptureAsync()
    {
        if (!_gridResizeCaptureRegistered || _gridJsModule == null)
            return;

        // Cleared before the call, not after it: a press that starts while the call is in
        // flight must register its own capture, which the browser then installs after this
        // removal (interop calls run in the order they were sent).
        _gridResizeCaptureRegistered = false;
        try
        {
            await _gridJsModule.InvokeVoidAsync("unregisterGridResizeCapture", _gridHostElement);
        }
        catch (Exception)
        {
            // Best-effort teardown.
        }
    }

    [JSInvokable]
    public async Task ContinueGridResizeFromBrowserAsync(double clientX, double clientY)
    {
        if (_resizingCol != null)
        {
            var wasDragged = _columnResizeDragged;
            await HandleResizeMove(clientX);
            // Interop calls do not render. The move that turns a press into a drag must, once,
            // to raise the overlay that carries the rest of the drag.
            if (!wasDragged && _columnResizeDragged)
                await InvokeAsync(StateHasChanged);
        }
        else if (_resizingRowIndex >= 0)
            await HandleRowResizeMove(clientY);
    }

    [JSInvokable]
    public async Task EndGridResizeFromBrowserAsync(double clientX, double clientY)
    {
        // The capture's calls render nothing by themselves, and the overlay a drag raised must
        // go with the press even when no host callback re-renders the grid.
        if (_resizingCol != null)
        {
            await HandleResizeMove(clientX);
            var ending = EndResize();
            await InvokeAsync(StateHasChanged);
            await ending;
        }
        else if (_resizingRowIndex >= 0)
        {
            await HandleRowResizeMove(clientY);
            await EndRowResize();
            await InvokeAsync(StateHasChanged);
        }
    }

    // ── Render Helpers ───────────────────────────────────────────────────

    private RenderFragment RenderEditRow() => builder =>
    {
        if (_rowEditContext == null)
        {
            BuildEditRow(builder);
            return;
        }

        builder.OpenComponent<CascadingValue<EditContext>>(0);
        builder.AddAttribute(1, "Value", _rowEditContext);
        builder.AddAttribute(2, "IsFixed", false);
        builder.AddAttribute(3, "ChildContent", (RenderFragment)BuildEditRow);
        builder.CloseComponent();
    };

    private void BuildEditRow(RenderTreeBuilder builder)
    {
        builder.OpenElement(0, "tr");
        builder.AddAttribute(1, "class", "fx-row fx-edit-row");
        builder.AddEventStopPropagationAttribute(90, "onkeydown", true);

        if (ShowRowReorderColumn)
        {
            builder.OpenElement(9, "td");
            builder.AddAttribute(10, "class", "fx-cell fx-row-reorder-cell disabled");
            builder.AddAttribute(11, "style", RowReorderColumnStyle);
            builder.CloseElement();
        }

        if (ShowRowSelectorHandleColumn)
        {
            builder.OpenElement(6, "td");
            builder.AddAttribute(7, "class", "fx-cell fx-row-selector-cell");
            builder.AddAttribute(8, "style", RowSelectorHandleColumnStyle);
            builder.CloseElement();
        }

        if (ShowCheckboxColumn)
        {
            builder.OpenElement(2, "td");
            builder.AddAttribute(3, "class", "fx-cell");
            builder.CloseElement();
        }

        if (ShowDetailExpandColumn)
        {
            builder.OpenElement(12, "td");
            builder.AddAttribute(13, "class", "fx-cell fx-detail-expand-cell");
            builder.AddAttribute(14, "style", "width:36px; min-width:36px;");
            builder.CloseElement();
        }

        // Grouped-column placeholders follow the same visibility/width rules
        // as the header and normal data rows.
        if (AllowGrouping && HideGroupedColumns && GroupedLayoutColumns.Count > 0)
        {
            foreach (var groupedColumn in GroupedLayoutColumns)
            {
                builder.OpenElement(4, "td");
                builder.AddAttribute(5, "class", "fx-cell fx-group-indent");
                builder.AddAttribute(15, "style", GetGroupedPlaceholderStyle(groupedColumn));
                builder.CloseElement();
            }
        }

        var validatorTemplateRendered = false;
        foreach (var col in VisibleColumns)
        {
            builder.OpenElement(10, "td");
            builder.AddAttribute(11, "class", "fx-cell fx-edit-cell");

            if (!validatorTemplateRendered
                && _rowEditContext != null
                && ValidationSettings?.ValidatorTemplate != null)
            {
                builder.AddContent(12, ValidationSettings.ValidatorTemplate(_rowEditContext));
                validatorTemplateRendered = true;
            }

            if (col.Commands is { Count: > 0 })
            {
                builder.OpenComponent<ButtonControl>(20);
                builder.AddAttribute(21, "BareStyle", true);
                builder.AddAttribute(22, "CssClass", "fx-cmd-btn fx-cmd-save");
                builder.AddAttribute(23, "OnClick", EventCallback.Factory.Create<MouseEventArgs>(this, SaveEdit));
                builder.AddAttribute(24, "ChildContent", (RenderFragment)(content => content.AddContent(0, "Save")));
                builder.CloseComponent();

                builder.OpenComponent<ButtonControl>(30);
                builder.AddAttribute(31, "BareStyle", true);
                builder.AddAttribute(32, "CssClass", "fx-cmd-btn fx-cmd-cancel");
                builder.AddAttribute(33, "OnClick", EventCallback.Factory.Create<MouseEventArgs>(this, CancelEdit));
                builder.AddAttribute(34, "ChildContent", (RenderFragment)(content => content.AddContent(0, "Cancel")));
                builder.CloseComponent();
            }
            else if (!string.IsNullOrEmpty(col.Field) && col.AllowEditing && !col.IsPrimaryKey)
            {
                if (col.EditTemplate != null && _editItem != null)
                {
                    builder.AddContent(40, col.EditTemplate((object)_editItem));
                }
                else
                {
                    builder.AddContent(50, RenderGeneratedRowEditor(col));
                }

                if (ValidationSettings?.ShowFieldMessages == true)
                {
                    foreach (var message in GetRowValidationMessages(col.Field))
                    {
                        builder.OpenElement(70, "div");
                        builder.AddAttribute(71, "class", "fx-edit-validation-message");
                        builder.AddAttribute(72, "role", "alert");
                        builder.AddContent(73, message);
                        builder.CloseElement();
                    }
                }
            }
            else
            {
                builder.AddContent(60, GetPropertyValue(_editItem, col.Field)?.ToString() ?? "");
            }

            builder.CloseElement(); // td
        }

        builder.CloseElement(); // tr

        if (!VisibleColumns.Any(column => column.Commands is { Count: > 0 }))
        {
            builder.OpenElement(74, "tr");
            builder.AddAttribute(75, "class", "fx-edit-actions-row");
            builder.OpenElement(76, "td");
            builder.AddAttribute(77, "colspan", Math.Max(1, TotalColumnCount));
            builder.OpenElement(78, "div");
            builder.AddAttribute(79, "class", "fx-edit-actions");

            builder.OpenComponent<ButtonControl>(80);
            builder.AddAttribute(81, "BareStyle", true);
            builder.AddAttribute(82, "CssClass", "fx-cmd-btn fx-cmd-cancel");
            builder.AddAttribute(83, "OnClick", EventCallback.Factory.Create<MouseEventArgs>(this, CancelEdit));
            builder.AddAttribute(84, "ChildContent", (RenderFragment)(content => content.AddContent(0, "Cancel")));
            builder.CloseComponent();

            builder.OpenComponent<ButtonControl>(85);
            builder.AddAttribute(86, "BareStyle", true);
            builder.AddAttribute(87, "CssClass", "fx-cmd-btn fx-cmd-save");
            builder.AddAttribute(88, "OnClick", EventCallback.Factory.Create<MouseEventArgs>(this, SaveEdit));
            builder.AddAttribute(89, "ChildContent", (RenderFragment)(content => content.AddContent(0, "Save")));
            builder.CloseComponent();

            builder.CloseElement();
            builder.CloseElement();
            builder.CloseElement();
        }

        var summaryMessages = ValidationSettings?.ShowValidationSummary == true
            ? GetRowValidationMessages()
            : Array.Empty<string>();
        if (summaryMessages.Count > 0)
        {
            builder.OpenElement(100, "tr");
            builder.AddAttribute(101, "class", "fx-edit-validation-summary-row");
            builder.OpenElement(102, "td");
            builder.AddAttribute(103, "colspan", Math.Max(1, TotalColumnCount));
            builder.OpenElement(104, "div");
            builder.AddAttribute(105, "class", "fx-edit-validation-summary");
            builder.AddAttribute(106, "role", "alert");
            foreach (var message in summaryMessages)
            {
                builder.OpenElement(107, "div");
                builder.AddContent(108, message);
                builder.CloseElement();
            }
            builder.CloseElement();
            builder.CloseElement();
            builder.CloseElement();
        }
    }

    private static string GetEditorInputType(GridColumn col)
    {
        if (col.Type == ColumnType.Date)
            return "date";
        if (col.Type == ColumnType.Password)
            return "password";

        return col.Type == ColumnType.Number && col.ShowNumericSpinner
            ? "number"
            : "text";
    }

    private string GetGeneratedEditorValue(GridColumn col)
    {
        var value = GetPropertyValue(_editItem, col.Field);
        if (value == null || value == DBNull.Value)
            return string.Empty;

        if (col.Type == ColumnType.Date)
        {
            if (value is DateOnly dateOnly)
                return dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (value is DateTime dateTime)
                return dateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (value is DateTimeOffset dateTimeOffset)
                return dateTimeOffset.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var text = Convert.ToString(value, CultureInfo.CurrentCulture) ?? string.Empty;
            if (DateOnly.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var parsedDate)
                || DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out parsedDate))
            {
                return parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            return string.Empty;
        }

        if (col.Type == ColumnType.Number)
        {
            if (value is double doubleValue && !double.IsFinite(doubleValue))
                return string.Empty;
            if (value is float floatValue && !float.IsFinite(floatValue))
                return string.Empty;
            return FormatPlainNumber(value);
        }

        return Convert.ToString(value, CultureInfo.CurrentCulture) ?? string.Empty;
    }

    private static string GetEditorInputStyle(GridColumn col)
    {
        var align = col.ResolvedTextAlign switch
        {
            TextAlign.Center => "center",
            TextAlign.Right => "right",
            _ => "left"
        };

        return $"text-align:{align};";
    }

    // ── Reflection Helpers ───────────────────────────────────────────────

    private ColumnState GetColumnState(string field)
    {
        if (!_columnStates.TryGetValue(field, out var state))
        {
            state = new ColumnState { Field = field };
            _columnStates[field] = state;
        }
        return state;
    }

    private static readonly ConcurrentDictionary<(Type ItemType, string FieldKey), PropertyAccessor?> PropertyAccessorCache = new();

    private sealed class PropertyAccessor
    {
        public PropertyAccessor(Type propertyType, Func<object, object?>? getter, Action<object, object?>? setter)
        {
            PropertyType = propertyType;
            Getter = getter;
            Setter = setter;
        }

        public Type PropertyType { get; }
        public Func<object, object?>? Getter { get; }
        public Action<object, object?>? Setter { get; }
        public bool CanRead => Getter != null;
        public bool CanWrite => Setter != null;
    }

    private static object? GetPropertyValue(object? item, string field)
    {
        if (item == null || string.IsNullOrEmpty(field)) return null;
        if (TryGetDictionaryValue(item, field, out var dictValue))
            return dictValue;

        var accessor = GetPropertyAccessor(item.GetType(), field);
        if (accessor?.CanRead != true)
            return null;

        try
        {
            return accessor.Getter!(item);
        }
        catch
        {
            return null;
        }
    }

    private void SetPropertyValue(object? item, string field, string? value)
    {
        _ = SetPropertyObjectValue(item, field, value);
    }

    private bool SetPropertyObjectValue(object? item, string field, object? value)
    {
        if (item == null || string.IsNullOrEmpty(field))
            return false;

        if (TrySetDictionaryValue(item, field, value))
        {
            InvalidateBlazorServerDisplayValue(item);
            return true;
        }

        var accessor = GetPropertyAccessor(item.GetType(), field);
        if (accessor?.CanWrite != true)
            return false;

        try
        {
            var converted = ConvertToPropertyType(value, accessor.PropertyType);
            accessor.Setter!(item, converted);
            InvalidateBlazorServerDisplayValue(item);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool GetBoolValue(object? item, string field)
    {
        var val = GetPropertyValue(item, field);
        return val switch
        {
            bool b => b,
            byte b => b != 0,
            short s => s != 0,
            int i => i != 0,
            long l => l != 0,
            decimal d => d != 0,
            double d => Math.Abs(d) > double.Epsilon,
            float f => Math.Abs(f) > float.Epsilon,
            string s when bool.TryParse(s, out var b) => b,
            string s when int.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var i) => i != 0,
            _ => false
        };
    }

    private static bool TryGetDictionaryValue(object item, string field, out object? value)
    {
        if (item is IDictionary<string, object> dict)
        {
            if (dict.TryGetValue(field, out value))
                return true;
            foreach (var kvp in dict)
            {
                if (string.Equals(kvp.Key, field, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
            }
        }
        else if (item is IDictionary<string, object?> dictNullable)
        {
            if (dictNullable.TryGetValue(field, out value))
                return true;
            foreach (var kvp in dictNullable)
            {
                if (string.Equals(kvp.Key, field, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
            }
        }

        value = null;
        return false;
    }

    private static bool TrySetDictionaryValue(object item, string field, object? value)
    {
        if (item is IDictionary<string, object> dict)
        {
            dict[field] = value ?? "";
            return true;
        }
        if (item is IDictionary<string, object?> dictNullable)
        {
            dictNullable[field] = value;
            return true;
        }
        return false;
    }

    private static PropertyAccessor? GetPropertyAccessor(Type itemType, string field)
    {
        if (string.IsNullOrWhiteSpace(field))
            return null;

        var key = (ItemType: itemType, FieldKey: field.ToUpperInvariant());
        return PropertyAccessorCache.GetOrAdd(key, static cacheKey => CreatePropertyAccessor(cacheKey.ItemType, cacheKey.FieldKey));
    }

    private static PropertyAccessor? CreatePropertyAccessor(Type itemType, string field)
    {
        var prop = itemType.GetProperty(field, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (prop == null || prop.GetIndexParameters().Length > 0)
            return null;

        Func<object, object?>? getter = null;
        if (prop.CanRead)
        {
            var instance = Expression.Parameter(typeof(object), "instance");
            var castInstance = Expression.Convert(instance, itemType);
            var propertyValue = Expression.Property(castInstance, prop);
            var boxed = Expression.Convert(propertyValue, typeof(object));
            getter = Expression.Lambda<Func<object, object?>>(boxed, instance).Compile();
        }

        Action<object, object?>? setter = null;
        if (prop.CanWrite)
        {
            var instance = Expression.Parameter(typeof(object), "instance");
            var value = Expression.Parameter(typeof(object), "value");
            var castInstance = Expression.Convert(instance, itemType);
            var castValue = Expression.Convert(value, prop.PropertyType);
            var assign = Expression.Assign(Expression.Property(castInstance, prop), castValue);
            setter = Expression.Lambda<Action<object, object?>>(assign, instance, value).Compile();
        }

        return new PropertyAccessor(prop.PropertyType, getter, setter);
    }

    private static object? ConvertToPropertyType(object? value, Type propertyType)
    {
        var nullableUnderlying = Nullable.GetUnderlyingType(propertyType);
        var targetType = nullableUnderlying ?? propertyType;
        var allowsNull = nullableUnderlying != null || !propertyType.IsValueType;

        if (value == null)
            return allowsNull ? null : Activator.CreateInstance(targetType);

        if (targetType.IsInstanceOfType(value))
            return value;

        if (value is string s)
        {
            if (string.IsNullOrEmpty(s))
                return allowsNull ? null : Activator.CreateInstance(targetType);

            if (targetType == typeof(DateTime))
                return DateTime.Parse(s, CultureInfo.InvariantCulture);

            if (targetType == typeof(DateTimeOffset))
                return DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);

            if (targetType == typeof(DateOnly))
                return DateOnly.Parse(s, CultureInfo.InvariantCulture);

            if (targetType == typeof(Guid))
                return Guid.Parse(s);

            if (targetType == typeof(bool))
            {
                if (bool.TryParse(s, out var parsedBool))
                    return parsedBool;
                if (string.Equals(s, "1", StringComparison.Ordinal))
                    return true;
                if (string.Equals(s, "0", StringComparison.Ordinal))
                    return false;
            }

            if (targetType.IsEnum)
                return Enum.Parse(targetType, s, ignoreCase: true);

            return Convert.ChangeType(s, targetType, CultureInfo.InvariantCulture);
        }

        if (targetType.IsEnum)
        {
            var enumUnderlying = Enum.GetUnderlyingType(targetType);
            var numeric = Convert.ChangeType(value, enumUnderlying, CultureInfo.InvariantCulture);
            return Enum.ToObject(targetType, numeric!);
        }

        if (targetType == typeof(Guid))
            return value is Guid g ? g : Guid.Parse(value.ToString() ?? string.Empty);

        return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
    }

    private string GetTableStyle()
    {
        var totalWidth = IsColumnVirtualizationActive
            ? GetColumnVirtualizedTableWidthPx()
            : GetTotalColumnWidthPx();
        // FitColumns keeps every column at its own width, so the table may end short of the
        // container (slack after the last column) or run past it (the scroll surface overflows
        // and a horizontal scrollbar appears). FillAvailable is the page's opt-in to stretch.
        return ColumnAutoFit.TableStyle(EffectiveWidthMode, totalWidth);
    }

    private string GetScrollSurfaceStyle()
    {
        return "width:100%;min-width:0;max-width:100%;";
    }

    private string GetGroupedPlaceholderStyle(GridColumn col)
    {
        var width = GetColumnWidthPx(col);
        if (width <= 0)
            width = 120;
        return $"width:{width}px;min-width:{width}px;max-width:{width}px;";
    }

    private double GetTotalColumnWidthPx()
    {
        var total = 0d;
        if (ShowCheckboxColumn)
            total += 50;
        if (ShowRowReorderColumn)
            total += RowReorderColumnWidth;
        if (ShowRowSelectorHandleColumn)
            total += ResolvedRowSelectorHandleWidth;
        if (ShowDetailExpandColumn)
            total += 36;

        if (AllowGrouping && HideGroupedColumns && GroupedLayoutColumns.Count > 0)
        {
            foreach (var gcol in GroupedLayoutColumns)
            {
                var width = GetColumnWidthPx(gcol);
                total += width > 0 ? width : 120;
            }
        }

        foreach (var col in VisibleColumns)
        {
            var width = GetColumnWidthPx(col);
            if (width > 0)
                total += width;
        }
        return total;
    }

    private static double GetColumnWidthPx(GridColumn col)
    {
        if (col.RuntimeWidth.HasValue)
            return col.RuntimeWidth.Value;

        var parsed = TryParseWidthPx(col.Width);
        return parsed ?? 0;
    }

    private static double? TryParseWidthPx(string? width) => ColumnAutoFit.TryParseWidthPx(width);

    // Runs at the TOP of every render pass (BeginGridRenderPass). Widths used
    // to be assigned only in OnAfterRender, so the first wire batch shipped
    // width-less columns at 0px and the width arrived in a SECOND batch — on a
    // slow link the last column visibly materialized seconds after the rest of
    // the header.
    private void EnsureAutoColumnWidthsBeforeRender()
    {
        if (!_autoWidthPending)
            return;
        _autoWidthPending = false;
        EnsureAutoColumnWidths();
    }

    private bool EnsureAutoColumnWidths()
    {
        if (_columnsContainer == null && !AutoGenerateColumns)
            return false;

        var sample = (DataSource?.Take(50).ToList()) ?? new List<TValue>();
        var changed = false;

        foreach (var col in GetEffectiveColumns())
        {
            if (!col.Visible)
                continue;
            if (col.RuntimeWidth.HasValue)
                continue;
            if (!string.IsNullOrWhiteSpace(col.Width))
                continue;

            var width = EstimateColumnWidth(col, sample);
            col.RuntimeWidth = width;
            changed = true;
        }

        return changed;
    }

    private double EstimateColumnWidth(GridColumn col, IReadOnlyList<TValue> sample)
        => ColumnAutoFit.EstimateWidth(col.DisplayHeader, sample.Select(item => GetCellDisplayValue(item, col)), col.Type == ColumnType.Number, ModernHeaderAllowancePx(col));

    // Modern theme header boxes (GridControl.razor.css, Modern block): 12px + 6px padding and 1px
    // borders when the header shows icons, and each icon's margin + box. The estimate adds the
    // same 8px of air beside the caption as the browser measurement does.
    private const double ModernHeaderEdgesPx = 12 + 6 + 2 + 8;
    private const double ModernSortArrowPx = 4 + 8;
    private const double ModernFilterClearPx = 4 + 12;
    private const double ModernFilterIconPx = 4 + 14;
    private const double ModernColumnMenuButtonPx = 3 + 16;
    // A measured Modern header already keeps 8px beside its caption; an unsorted sortable column
    // gets the rest of the sort arrow's room, plus 1px for the rounding of the width.
    private const double ModernUnsortedSortArrowPx = ModernSortArrowPx - 8 + 1;

    /// <summary>Under the Modern theme: the room the header needs beside its caption for the width
    /// estimate, that is its padding, borders and every icon it can show (sort arrow, filter clear
    /// badge, magnifier, column menu button), so the caption stays whole when the column is sorted
    /// and filtered. 0 for other themes and for a header with no icons: the plain estimate.</summary>
    private double ModernHeaderAllowancePx(GridColumn col)
    {
        if (_activeGridTheme != GridTheme.Modern)
            return 0;
        var icons = 0d;
        if (AllowSorting && col.AllowSorting)
            icons += ModernSortArrowPx;
        if (AllowFiltering && col.AllowFiltering && ShowHeaderFilterIcon)
            icons += ModernFilterClearPx + ModernFilterIconPx;
        else if (!string.IsNullOrEmpty(col.Field) && HasActiveColumnFilter(col.Field))
            icons += ModernFilterClearPx;
        if (ShowColumnMenuButton && (EnableHeaderContextMenu || ShowColumnMenu))
            icons += ModernColumnMenuButtonPx;
        return icons > 0 ? ModernHeaderEdgesPx + icons : 0;
    }

    /// <summary>Under the Modern theme a measured header holds the icons it shows now. A sortable
    /// column that is not sorted also gets the sort arrow's room, so a click on its header after a
    /// best fit keeps the caption whole.</summary>
    private void AddModernUnsortedSortArrowRoom(Dictionary<string, double> measured, List<GridColumn> columns)
    {
        if (!AllowSorting)
            return;
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var col in columns)
        {
            var field = col.Field;
            if (!col.AllowSorting || string.IsNullOrEmpty(field) || !done.Add(field))
                continue;
            if (_columnStates.TryGetValue(field, out var state) && state.SortDirection.HasValue)
                continue;
            if (measured.TryGetValue(field, out var px) && px > 0)
                measured[field] = px + ModernUnsortedSortArrowPx;
        }
    }

    private string GetCellDisplayValue(object? item, GridColumn col)
    {
        if (item is TValue row && ShowsBlankTrailingNewRow(row))
            return "";
        var rawVal = ResolveCellValue(item, col);
        var val = ResolveCellDisplayValue(item, col, rawVal);
        if (val == null) return "";

        if (col.DisplayFormatter != null)
            return col.DisplayFormatter(val);

        if (string.IsNullOrWhiteSpace(col.DisplayField)
            && TryGetEditOptionDisplayValue(col, item, val, out var optionText))
            return optionText;

        if (!string.IsNullOrEmpty(col.Format))
        {
            if (val is IFormattable formattable)
                return formattable.ToString(col.Format, CultureInfo.CurrentCulture);
        }

        if (col.Type == ColumnType.Number)
            return FormatPlainNumber(val);

        if (col.Type == ColumnType.Password)
            return new string('*', val.ToString()?.Length ?? 0);

        return val.ToString() ?? "";
    }

    private string GetColumnSearchText(TValue item, GridColumn col)
    {
        var rawText = ResolveCellValue(item, col)?.ToString() ?? "";
        var displayText = GetCellDisplayValue(item, col);
        return CombineFilterSearchText(rawText, displayText);
    }

    private object? GetCellExportValue(object? item, GridColumn col)
    {
        var val = ResolveCellValue(item, col);
        if (val == null)
            return null;

        if (col.DisplayFormatter != null)
            return GetCellDisplayValue(item, col);

        if (col.Type == ColumnType.CheckBox)
            return val is bool boolValue ? (boolValue ? 1 : 0) : val;

        return GetCellDisplayValue(item, col);
    }

    private object? GetCellXlsxValue(object? item, GridColumn col)
    {
        var value = ResolveCellValue(item, col);
        if (value == null || value == DBNull.Value)
            return null;

        if (col.DisplayFormatter != null)
        {
            var formatted = GetCellDisplayValue(item, col);
            return formatted.Length == 0 ? null : formatted;
        }

        if (col.Type == ColumnType.CheckBox)
            return value is bool boolValue ? (boolValue ? 1 : 0) : value;

        // Preserve true spreadsheet types for arithmetic, sorting and native
        // Excel number/date formatting. Complex/template/display-field values
        // retain the same human-readable representation as other exports.
        return value is byte or sbyte or short or ushort or int or uint
            or long or ulong or float or double or decimal
            or DateTime or DateOnly or DateTimeOffset or TimeOnly or TimeSpan
            or bool
                ? value
                : GetCellDisplayValue(item, col);
    }

    private static string FormatPlainNumber(object value)
    {
        if (value is byte or sbyte or short or ushort or int or uint or long or ulong)
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

        if (value is decimal decimalValue)
            return decimalValue.ToString("0.#############################", CultureInfo.InvariantCulture);

        if (value is double doubleValue)
            return doubleValue.ToString("0.#############################", CultureInfo.InvariantCulture);

        if (value is float floatValue)
            return floatValue.ToString("0.#############################", CultureInfo.InvariantCulture);

        if (value is IFormattable formattable)
            return formattable.ToString(null, CultureInfo.InvariantCulture) ?? "";

        return value.ToString() ?? "";
    }

    private object? ResolveCellValue(object? item, GridColumn col)
    {
        if (!string.IsNullOrWhiteSpace(col.Formula))
            return EvaluateFormula(item, col.Formula);

        var val = GetPropertyValue(item, col.Field);
        if (AllowCellFormulas && val is string text && text.TrimStart().StartsWith('='))
            return EvaluateFormula(item, text);

        return val;
    }

    private object? ResolveCellDisplayValue(object? item, GridColumn col, object? rawValue)
    {
        if (!string.IsNullOrWhiteSpace(col.DisplayField))
        {
            var displayValue = GetPropertyValue(item, col.DisplayField);
            if (!IsEmptyDisplayValue(displayValue))
                return displayValue;
        }

        return rawValue;
    }

    private static bool IsEmptyDisplayValue(object? value)
    {
        if (value is null or DBNull)
            return true;

        return value is string text && string.IsNullOrWhiteSpace(text);
    }

    private object? EvaluateFormula(object? item, string formula)
    {
        if (item == null || string.IsNullOrWhiteSpace(formula))
            return null;

        var expression = formula.Trim();
        if (expression.StartsWith('='))
            expression = expression[1..];

        expression = ReplaceBracketedFormulaReferences(item, expression);
        expression = ReplaceBareFormulaReferences(item, expression);

        try
        {
            var result = new System.Data.DataTable().Compute(expression, null);
            return result == DBNull.Value ? null : result;
        }
        catch
        {
            return $"#{formula.TrimStart('=')}";
        }
    }

    private string ReplaceBracketedFormulaReferences(object item, string expression)
    {
        return Regex.Replace(expression, @"\[(?<field>[^\]]+)\]", match =>
        {
            var field = match.Groups["field"].Value;
            return FormulaValueLiteral(GetPropertyValue(item, field));
        });
    }

    private string ReplaceBareFormulaReferences(object item, string expression)
    {
        foreach (var field in GetFormulaCandidateFields(item).OrderByDescending(field => field.Length))
        {
            var pattern = $@"(?<![\w.]){Regex.Escape(field)}(?![\w.])";
            expression = Regex.Replace(expression, pattern, _ => FormulaValueLiteral(GetPropertyValue(item, field)));
        }

        return expression;
    }

    private IEnumerable<string> GetFormulaCandidateFields(object item)
    {
        if (item is IDictionary<string, object> dict)
            return dict.Keys;
        if (item is IDictionary<string, object?> nullableDict)
            return nullableDict.Keys;

        return item.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetIndexParameters().Length == 0)
            .Select(property => property.Name);
    }

    private static string FormulaValueLiteral(object? value)
    {
        if (value == null || value == DBNull.Value)
            return "0";
        if (value is bool boolValue)
            return boolValue ? "1" : "0";
        if (value is IFormattable formattable)
            return formattable.ToString(null, CultureInfo.InvariantCulture) ?? "0";

        return double.TryParse(value.ToString(), NumberStyles.Any, CultureInfo.CurrentCulture, out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : "0";
    }

    private TValue CreateNewItem()
    {
        if (NewItemFactory != null)
            return NewItemFactory();

        return Activator.CreateInstance<TValue>()
            ?? throw new InvalidOperationException($"Unable to create a new instance of {typeof(TValue).Name}. Configure NewItemFactory for this grid.");
    }

    private TValue CloneItem(TValue source)
    {
        if (CloneFactory != null)
            return CloneFactory(source);

        var clone = CreateNewItem();

        // Dictionary-shaped rows (e.g. FDBGrid's GridRow which inherits
        // Dictionary<string, object?>) carry their data in the dictionary
        // entries, not in CLR properties. CopyProperties would only see
        // Dictionary's readonly meta-properties (Count / Keys / Values /
        // Comparer) and copy nothing → the edit overlay would render
        // blank. Detect both nullable and non-nullable dictionary shapes
        // and clone entry-wise. Falls back to property-copy for the
        // typical case (concrete row types with normal properties).
        if (source is IDictionary<string, object?> srcDictN
            && clone is IDictionary<string, object?> tgtDictN)
        {
            tgtDictN.Clear();
            foreach (var kvp in srcDictN)
                tgtDictN[kvp.Key] = kvp.Value;
        }
        else if (source is IDictionary<string, object> srcDict
            && clone is IDictionary<string, object> tgtDict)
        {
            tgtDict.Clear();
            foreach (var kvp in srcDict)
                tgtDict[kvp.Key] = kvp.Value;
        }
        else
        {
            CopyProperties(source!, clone!);
        }

        return clone;
    }

    private static void CopyProperties(object source, object target)
    {
        foreach (var prop in source.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            // Skip indexer properties (e.g. FDBGrid's `GridRow.this[string]`).
            // GetProperties returns them alongside plain properties, but
            // GetValue/SetValue on an indexer requires the index arguments —
            // calling them without args throws TargetParameterCountException.
            // The grid never edits indexed values via this clone path; the
            // dictionary backing the indexer is its own property and gets
            // copied separately if also exposed (or by ref).
            if (prop.GetIndexParameters().Length > 0) continue;
            if (prop.CanRead && prop.CanWrite)
                prop.SetValue(target, prop.GetValue(source));
        }
    }

    // ── Public API Methods (SyncFusion equivalent) ───────────────────────
    public int TotalPages => _pageState.TotalPages;
    public int CurrentPage => _pageState.CurrentPage;

    public Task GoToPageAsync(int page) => GoToPage(page);

    public IEnumerable<TValue> GetSelectedRecords() => GetSelectedRecordList();

    /// <summary>
    /// Returns loaded records matching the current filters and search, before paging.
    /// With ItemsProvider this is the loaded provider window, not the entire database result.
    /// </summary>
    public IReadOnlyList<TValue> GetFilteredRecords() => FilteredData.ToList();

    /// <summary>The rows on screen in display order: filtered, sorted and, when paging is
    /// active, the current page only (what a "move all" of the visible batch should take).</summary>
    public IReadOnlyList<TValue> GetCurrentViewRecords() => PagedData.ToList();

    /// <summary>
    /// Terminal-cell state for <see cref="GridTabNavigationMode.WrapRowsUntilEdge"/>,
    /// rendered as data-fx-grid-tab-edge so the PageControl graph's capture-phase
    /// keydown can tell whether this Tab leaves the grid ("first"/"last"/"both")
    /// or belongs to the grid's own cell navigation ("none").
    /// </summary>
    private string TabTerminalEdgeState
    {
        get
        {
            var columns = VisibleColumns.ToList();
            var rows = GetKeyboardNavigationRowItems();
            // An empty grid has nothing to navigate — Tab passes straight through.
            if (columns.Count == 0 || rows.Count == 0)
                return "both";
            if (!_activeCell.HasValue)
                return "none";

            var active = _activeCell.Value;
            var item = GetItemAtResolvedRowIndex(active.RowIndex);
            var displayRowIndex = item == null
                ? -1
                : ResolveKeyboardDisplayRowIndex(rows, item, active.RowIndex);
            if (displayRowIndex < 0)
                return "none";

            if (!TryFindSelectableGridEdge(rows, columns, false, out var firstRow, out var firstCell)
                || !TryFindSelectableGridEdge(rows, columns, true, out var lastRow, out var lastCell))
                return "both";

            var atFirst = displayRowIndex == firstRow && active.CellIndex <= firstCell;
            var atLast = displayRowIndex == lastRow && active.CellIndex >= lastCell;
            return atFirst && atLast ? "both" : atFirst ? "first" : atLast ? "last" : "none";
        }
    }

    public Task<List<TValue>> GetSelectedRecordsAsync() =>
        Task.FromResult(GetSelectedRecordList());

    public IEnumerable<TValue> GetSelectedRecordsForColumn(string? field) =>
        GetSelectedRecordList(field);

    public Task<List<TValue>> GetSelectedRecordsForColumnAsync(string? field) =>
        Task.FromResult(GetSelectedRecordList(field));

    public Task<List<(int RowIndex, int CellIndex)>> GetSelectedRowCellIndexesAsync() =>
        Task.FromResult(_selectedCells.ToList());

    private List<TValue> GetSelectedRecordList(string? field = null)
    {
        if (SelectionSettingsRef?.Mode != SelectionMode.Cell || _selectedCells.Count == 0)
            return _selectedItems.ToList();

        var columnIndex = ResolveVisibleColumnIndex(field);
        if (!string.IsNullOrWhiteSpace(field) && columnIndex < 0)
            return new List<TValue>();

        var records = new List<TValue>();
        var seen = new HashSet<TValue>();
        foreach (var cell in _selectedCells
                     .Where(c => columnIndex < 0 || c.CellIndex == columnIndex)
                     .OrderBy(c => c.RowIndex)
                     .ThenBy(c => c.CellIndex))
        {
            var item = GetItemAtResolvedRowIndex(cell.RowIndex);
            if (item != null && seen.Add(item))
                records.Add(item);
        }

        return records;
    }

    public int? GetCurrentRowIndex() => _lastSelectedRowIndex;

    /// <summary>
    /// The group header that is current: the one last clicked (or right-clicked, with
    /// <see cref="FocusGroupHeaderOnContextMenu"/>), as the grid last built its groups, so rows
    /// reloaded since then are in it. Null once a record, a cell or another selection is current,
    /// when no group header was clicked, or when that group no longer exists.
    /// </summary>
    public GroupResult<TValue>? GetCurrentGroup()
    {
        if (_focusedGroup is null || _focusedGroupPath is null
            || !string.Equals(_focusedGroup.GroupPath, _focusedGroupPath, StringComparison.Ordinal)
            || _activeCell.HasValue || _selectedItems.Count > 0 || _selectedCells.Count > 0)
            return null;
        var groups = UsesProviderGrouping ? _providerRootGroups : _passGroups;
        return groups is null ? null : FindGroupByPath(groups, _focusedGroupPath);
    }

    private static GroupResult<TValue>? FindGroupByPath(IEnumerable<GroupResult<TValue>> groups, string path)
    {
        foreach (var group in groups)
        {
            if (string.Equals(group.GroupPath, path, StringComparison.Ordinal))
                return group;
            if (path.StartsWith(group.GroupPath + "/", StringComparison.Ordinal)
                && FindGroupByPath(group.SubGroups, path) is { } child)
                return child;
        }
        return null;
    }

    public TValue? GetCurrentRecord()
    {
        if (_activeCell.HasValue)
        {
            var item = GetItemAtResolvedRowIndex(_activeCell.Value.RowIndex);
            if (item != null)
                return item;
        }

        if (_lastSelectedItem != null)
            return _lastSelectedItem;

        if (_lastSelectedRowIndex.HasValue)
        {
            var item = GetItemAtResolvedRowIndex(_lastSelectedRowIndex.Value);
            if (item != null)
                return item;
        }

        return _selectedItems.LastOrDefault();
    }

    /// <summary>The field of the one column that holds every selected cell; empty when no
    /// cell is selected or the cells span several columns. Unlike
    /// <see cref="GetCurrentColumnField"/> it does not follow the active cell, which
    /// Shift+Left/Right moves while a single-column mass-edit band stays put.</summary>
    public string GetSelectedCellsColumnField()
    {
        if (_selectedCells.Count == 0)
            return string.Empty;
        var cellIndex = _selectedCells.First().CellIndex;
        if (_selectedCells.Any(cell => cell.CellIndex != cellIndex))
            return string.Empty;
        return VisibleColumns.ElementAtOrDefault(cellIndex)?.Field ?? string.Empty;
    }

    public string GetCurrentColumnField()
    {
        var columns = VisibleColumns.ToList();

        if (_activeCell.HasValue
            && _activeCell.Value.CellIndex >= 0
            && _activeCell.Value.CellIndex < columns.Count)
        {
            return columns[_activeCell.Value.CellIndex].Field ?? string.Empty;
        }

        if (_lastSelectedCell.HasValue
            && _lastSelectedCell.Value.CellIndex >= 0
            && _lastSelectedCell.Value.CellIndex < columns.Count)
        {
            return columns[_lastSelectedCell.Value.CellIndex].Field ?? string.Empty;
        }

        return string.Empty;
    }

    public void ClearSelection()
    {
        _selectedItems.Clear();
        _selectedCells.Clear();
        _pointerFillCell = null;
        _cellDragAnchor = null;
        _isCellDragSelecting = false;
        ResetRowSelectionTypeAheadTarget();
        _ = InvokeAsync(StateHasChanged);
        _ = NotifySelectionChangedAsync(GridSelectionChangeSource.Programmatic);
    }

    public async Task ClearSelectionAsync()
    {
        _selectedItems.Clear();
        _selectedCells.Clear();
        ResetRowSelectionTypeAheadTarget();
        await InvokeAsync(StateHasChanged);
        await NotifySelectionChangedAsync(GridSelectionChangeSource.Programmatic);
    }

    /// <summary>Clears the active-cell / last-selected-cell cues without touching row or
    /// cell selections. VB6 flexgrids move the current cell during SaveData walks, so a
    /// post-save highlight lingering on the edited column has no legacy equivalent —
    /// hosts call this after a save to drop the cue.</summary>
    public async Task ClearActiveCellAsync()
    {
        _activeCell = null;
        _lastSelectedCell = null;
        await InvokeAsync(StateHasChanged);
    }

    public void SelectRow(int rowIndex)
    {
        var list = PagedData.ToList();
        if (rowIndex >= 0 && rowIndex < list.Count)
        {
            var item = list[rowIndex];
            if ((SelectionSettingsRef?.Type ?? SelectionType.Single) == SelectionType.Single)
                _selectedItems.Clear();

            if (!_selectedItems.Contains(item))
                _selectedItems.Add(item);

            _lastSelectedItem = item;
            _lastSelectedRowIndex = ResolveRowIndex(item, rowIndex);
            _ = InvokeAsync(StateHasChanged);
            _ = NotifySelectionChangedAsync(GridSelectionChangeSource.Programmatic);
        }
    }

    public Task SelectRowIndexAsync(int rowIndex)
    {
        SelectRow(rowIndex);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Selects a record without moving it when it is already visible. An
    /// off-screen row is positioned at the top, with selection and browser
    /// scroll composed into one paint.
    /// </summary>
    public async Task SelectAndRevealRowAsync(TValue item, bool clearExistingSelection = false)
    {
        var index = PagedData.ToList().IndexOf(item);
        if (index < 0)
            return;

        await SelectAndRevealRowCoreAsync(item, index, clearExistingSelection);
    }

    /// <summary>Selects and reveals a displayed row without moving it when already visible.</summary>
    public async Task SelectAndRevealRowAsync(int rowIndex, bool clearExistingSelection = false)
    {
        var rows = PagedData as IList<TValue> ?? PagedData.ToList();
        if (rowIndex < 0 || rowIndex >= rows.Count)
            return;

        await SelectAndRevealRowCoreAsync(rows[rowIndex], rowIndex, clearExistingSelection);
    }

    /// <summary>
    /// True when the last scroll sync put <paramref name="displayRowIndex"/> wholly
    /// on screen and the current row window covers every visible row, so a reveal
    /// can leave the window where it is.
    /// </summary>
    /// <remarks>
    /// The rows sit below the sticky header inside the scrollport, so the rows on
    /// screen span scrollTop to scrollTop + clientHeight - header. The browser's reveal
    /// (<c>scrollSelectedGridRowToTop</c>, only if needed) leaves a row in place only
    /// when it lies wholly between the header and the bottom edge; any other row is
    /// scrolled to the top, and a kept window would end above the new screen.
    /// </remarks>
    private bool RowWindowCoversVisibleRow(int displayRowIndex, int rowCount, int maxStart)
    {
        if (_lastWindowClientHeight <= 0 || _winStart < 0 || _winStart > maxStart)
            return false;

        const double edge = 0.5;   // the browser's edge tolerance
        var rowH = _rowHeightPx <= 0 ? 16 : _rowHeightPx;
        var rowsTop = _lastWindowScrollTop;
        var rowsBottom = _lastWindowScrollTop + Math.Max(0, _lastWindowClientHeight - Math.Max(0, _measuredHeaderPx));
        var firstWhole = Math.Max(0, (int)Math.Ceiling((rowsTop - edge) / rowH));
        var lastWholeExclusive = Math.Min(rowCount, (int)Math.Floor((rowsBottom + edge) / rowH));
        var firstVisible = Math.Max(0, (int)Math.Floor(rowsTop / rowH));
        var lastVisibleExclusive = Math.Min(rowCount, (int)Math.Ceiling(rowsBottom / rowH));
        return displayRowIndex >= firstWhole
            && displayRowIndex < lastWholeExclusive
            && _winStart <= firstVisible
            && _winStart + _winCount >= lastVisibleExclusive;
    }

    private async Task SelectAndRevealRowCoreAsync(
        TValue item,
        int displayRowIndex,
        bool clearExistingSelection)
    {
        await EnsureGridMetricsMeasuredAsync();

        // The target window, selection, and reveal token are rendered together.
        // The existing browser-side MutationObserver aligns the row before that
        // DOM update can paint; ApplyPendingRowRevealAsync remains the fallback.
        _initialScrollResetOnFirstRenderPending = false;
        _initialScrollResetOnFirstDataPending = false;
        _pendingWindowScrollReset = false;

        if (UseRowWindowing)
        {
            var rows = PagedData as IList<TValue> ?? PagedData.ToList();
            var maxStart = Math.Max(0, rows.Count - _winCount);

            // Include the target plus the normal lead-in buffer before moving
            // the scrollbar. Otherwise a far-away selected row has no DOM row
            // for the scroll reader to retain on its next render pass. A row
            // already on screen keeps the window: the browser does not scroll
            // then, and a window started at the row less the overscan would
            // leave the screen's upper rows unrendered when more rows than the
            // overscan are visible above it.
            if (!RowWindowCoversVisibleRow(displayRowIndex, rows.Count, maxStart))
                _winStart = Math.Clamp(displayRowIndex - EffectiveWindowOverscanRows, 0, maxStart);
            _lastWindowListSignature = ComputeWindowListSignature(rows);
            ClearPreserveRowWindowOnNextListChange();
            _pendingWindowScrollReset = false;
        }

        if (clearExistingSelection
            || (SelectionSettingsRef?.Type ?? SelectionType.Single) == SelectionType.Single)
        {
            _selectedItems.Clear();
        }

        if (!_selectedItems.Contains(item))
            _selectedItems.Add(item);

        _lastSelectedItem = item;
        var resolvedRowIndex = ResolveRowIndex(item, displayRowIndex);
        _lastSelectedRowIndex = resolvedRowIndex;

        // Arrows and Enter start from the active cell, so a revealed row
        // without one leaves the grid keyboard-dead.
        var revealColumns = VisibleColumns.ToList();
        var revealCellIndex = _activeCell.HasValue
            && _activeCell.Value.CellIndex >= 0
            && _activeCell.Value.CellIndex < revealColumns.Count
                ? _activeCell.Value.CellIndex
                : revealColumns.FindIndex(IsKeyboardNavigationTargetColumn);
        if (revealCellIndex >= 0)
        {
            _activeCell = (resolvedRowIndex, revealCellIndex);
            _lastSelectedCell = _activeCell.Value;
        }

        // The target window and selected state are now emitted together in one
        // render. Changing the token also handles revealing the same row again.
        _pendingRowRevealIndex = displayRowIndex;
        _pendingRowRevealToken++;
        _pendingRowRevealAttempts = 0;
        await InvokeAsync(StateHasChanged);
        await NotifySelectionChangedAsync(GridSelectionChangeSource.Programmatic);
    }

    /// <summary>
    /// Fires <see cref="GridControlEvents{TValue}.SelectionChanged"/> with
    /// the current selected-row count. Centralizes the "selection set
    /// changed" notification so consumers can update count labels / status
    /// bars in real time even during drag-select (where per-row events are
    /// intentionally suppressed). Call after every mutation of
    /// <c>_selectedItems</c>; the event is no-op when no consumer subscribes.
    /// </summary>
    private async Task NotifySelectionChangedAsync(GridSelectionChangeSource source = GridSelectionChangeSource.Unknown,
        bool keepTypeAhead = false)
    {
        if (CellSelectablePredicate != null && SelectionSettingsRef?.Mode == SelectionMode.Cell)
            _selectedCells.RemoveWhere(c => !IsCellSelectable(c.RowIndex, c.CellIndex));
        if (!keepTypeAhead && _selectedItems.Count <= 1)
            ResetRowSelectionTypeAheadTarget();

        if (!keepTypeAhead && _selectedItems.Count <= 1 && _typeAheadBuffer.Length > 0)
        {
            _typeAheadBuffer = "";
            await NotifyTypeAheadChangedAsync();
        }

        var count = SelectionSettingsRef?.Mode == SelectionMode.Cell
            ? _selectedCells.Count
            : _selectedItems.Count;

        if (source != GridSelectionChangeSource.Programmatic && count > 0)
            LogGridAction("SelectionChanged", $"{count} selected", source.ToString());

        if (EventsRef?.SelectionChanged.HasDelegate == true)
            await EventsRef.SelectionChanged.InvokeAsync(count);

        if (EventsRef?.SelectionChangedDetailed.HasDelegate == true)
            await EventsRef.SelectionChangedDetailed.InvokeAsync(new GridSelectionChangedArgs
            {
                Count = count,
                Source = source
            });

        await NotifyGridStateChangedAsync(GridStateChangeKind.Selection);
    }

    public async Task SelectCellAsync((int RowIndex, int CellIndex) cell, bool isCtrlPressed = false)
    {
        if (!IsCellSelectable(cell.RowIndex, cell.CellIndex))
            return;
        if (!isCtrlPressed)
        {
            _selectedCells.Clear();
        }

        if (!_selectedCells.Contains(cell))
        {
            _selectedCells.Add(cell);
        }

        // Make it the navigation origin too. Arrow keys start from _activeCell, so
        // without this a programmatically selected cell is highlighted but the
        // keyboard has nowhere to move from.
        _activeCell = cell;
        _lastSelectedCell = cell;
        // A programmatic selection (Find, restoring a row) brings the cell into view.
        _pendingActiveCellScrollIntoView = true;

        await InvokeAsync(StateHasChanged);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Selection);
    }

    public async Task SelectCellsAsync(IEnumerable<(int RowIndex, int CellIndex)> cells)
    {
        _selectedCells.Clear();
        _selectedCells.UnionWith(cells.Where(c => IsCellSelectable(c.RowIndex, c.CellIndex)));
        await InvokeAsync(StateHasChanged);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Selection);
    }

    public async Task SortByColumnAsync(string field, SortDirection direction)
    {
        foreach (var kvp in _columnStates) kvp.Value.SortDirection = null;
        _sortPriorityFields.Clear();
        GetColumnState(field).SortDirection = direction;
        EnsureSortPriority(field);
        ResetToFirstPage();
        if (UsesItemsProvider)
            await ReloadItemsAsync();
        await InvokeAsync(StateHasChanged);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Sorting);
    }

    public async Task FilterByColumnAsync(string field, string value)
    {
        var state = GetColumnState(field);
        state.FilterValue = value;
        state.FilterOperator = TextFilterOperator.Contains;
        state.CheckedNumericRangeKeys.Clear();
        state.UseNumericRangeFilter = false;
        state.NumericFilterMin = null;
        state.NumericFilterMax = null;
        state.UseNumericBoundsFilter = false;
        ResetToFirstPage();
        if (UsesItemsProvider)
            await ReloadItemsAsync();
        await InvokeAsync(StateHasChanged);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Filtering);
    }

    public async Task ClearFilteringAsync()
    {
        ClearAllFilterState();
        // Not in ClearAllFilterState: a DataSource swap clears filters too and keeps the scroll offset.
        ResetToFirstPage();
        if (UsesItemsProvider)
            await ReloadItemsAsync();
        await InvokeAsync(StateHasChanged);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Filtering);
    }

    public async Task AddRecordAsync(TValue record)
    {
        var list = DataSource as IList<TValue>;
        list?.Add(record);
        await InvokeAsync(StateHasChanged);
    }

    public Task<TValue> AppendRow(string? editField = null, bool beginEdit = true) =>
        AppendRowAsync(editField, beginEdit);

    public Task<TValue> AppendRow(TValue record, string? editField = null, bool beginEdit = true) =>
        AppendRowAsync(record, editField, beginEdit);

    public Task<TValue> InsertRow(int rowIndex, string? editField = null, bool beginEdit = true) =>
        InsertRowAsync(rowIndex, editField, beginEdit);

    public Task<TValue> InsertRow(int rowIndex, TValue record, string? editField = null, bool beginEdit = true) =>
        InsertRowAsync(rowIndex, record, editField, beginEdit);

    public Task<TValue> AppendRowAsync(string? editField = null, bool beginEdit = true) =>
        AppendRowAsync(CreateNewItem(), editField, beginEdit);

    public Task<TValue> AppendRowAsync(TValue record, string? editField = null, bool beginEdit = true)
    {
        var list = GetMutableDataSource();
        return InsertRowAsync(list.Count, record, editField, beginEdit);
    }

    public Task<TValue> InsertRowAsync(int rowIndex, string? editField = null, bool beginEdit = true) =>
        InsertRowAsync(rowIndex, CreateNewItem(), editField, beginEdit);

    public async Task<TValue> InsertRowAsync(int rowIndex, TValue record, string? editField = null, bool beginEdit = true)
    {
        var list = GetMutableDataSource();
        var insertIndex = Math.Clamp(rowIndex, 0, list.Count);
        list.Insert(insertIndex, record);

        if (beginEdit && !string.IsNullOrWhiteSpace(editField))
        {
            await BeginEditCellAsync(record, editField);
        }
        else if (beginEdit)
        {
            await BeginEditFirstProgrammaticCellAsync(record);
        }
        else
        {
            await InvokeAsync(StateHasChanged);
        }

        return record;
    }

    public async Task DeleteRecordAsync(TValue record)
    {
        var list = DataSource as IList<TValue>;
        list?.Remove(record);
        var wasSelected = _selectedItems.Remove(record);
        await InvokeAsync(StateHasChanged);
        if (wasSelected) await NotifySelectionChangedAsync(GridSelectionChangeSource.Programmatic);
    }

    public async Task GroupByColumnAsync(string field)
    {
        await AddGroup(field);
        await InvokeAsync(StateHasChanged);
    }

    public async Task UngroupColumnAsync(string field)
    {
        await RemoveGroup(field);
        await InvokeAsync(StateHasChanged);
    }

    public async Task ClearGroupingAsync()
    {
        _groupDescriptors.Clear();
        ResetToFirstPage();
        if (UsesItemsProvider)
            await ReloadItemsAsync();
        await InvokeAsync(StateHasChanged);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Grouping);
    }

    public async Task RefreshAsync()
    {
        InvalidateBlazorServerOptimizationCaches();
        _gridMetricsAttemptSignature = null;
        _gridMetricsResetGeneration++;
        await InvokeAsync(StateHasChanged);
    }

    public Task Refresh() => RefreshAsync();

    // ══════════════════════════════════════════════════════════════════════
    // ── BEST FIT (column auto-size) ──────────────────────────────────────
    // ══════════════════════════════════════════════════════════════════════

    /// <summary>Sizes every visible column to its content.</summary>
    public Task AutoFitColumnsAsync()
        => AutoFitCoreAsync(Columns.Where(IsColumnVisible).ToList());

    /// <summary>Sizes one column to its content.</summary>
    public Task AutoFitColumnAsync(string field)
    {
        var col = Columns.FirstOrDefault(
            c => string.Equals(c.Field, field, StringComparison.OrdinalIgnoreCase));
        return col == null ? Task.CompletedTask : AutoFitCoreAsync(new List<GridColumn> { col });
    }

    /// <summary>Double-click on the resize grip. The two mousedowns that precede a
    /// double-click each opened a drag, so the capture is torn down first — silently,
    /// since neither one moved the column and re-persisting them would be noise.</summary>
    private async Task HandleResizeHandleDoubleClickAsync(GridColumn col)
    {
        // The second mousedown may already have fitted this column. Its following
        // native dblclick must not repeat measurement or layout persistence.
        if (_gripAutoFitHandled)
        {
            _gripAutoFitHandled = false;
            return;
        }
        if (!AllowResizing || !col.AllowResizing || !AllowColumnAutoFit)
            return;

        _gripClicks.Reset();
        _resizingCol = null;
        await UnregisterGridResizeCaptureAsync();
        var modeChanged = await ExitPageWidthForManualSizingAsync();
        await AutoFitCoreAsync(new List<GridColumn> { col }, persist: true, forceStateRender: modeChanged);
    }

    /// <summary>Applies best-fit widths and raises the resize / layout events ONCE for
    /// the whole batch, so a host's OnLayoutChanged persistence keeps working unchanged.
    /// The sizing is <see cref="ColumnAutoFit.ComputeBestFit"/>, shared with TreeGridControl.</summary>
    private async Task AutoFitCoreAsync(List<GridColumn>? columns, bool persist = true, bool forceStateRender = false)
    {
        if (columns == null || columns.Count == 0)
        {
            if (forceStateRender)
                await InvokeAsync(StateHasChanged);
            return;
        }

        var targets = columns.Where(c => c != null && IsColumnVisible(c) && c.AllowAutoFit).ToList();
        if (targets.Count == 0)
        {
            if (forceStateRender)
                await InvokeAsync(StateHasChanged);
            return;
        }

        // The view is read once per fit: the estimate sample and the every-row texts share it.
        var rows = BuildAutoFitRows(out var rowsAreView);
        var sampleSize = Math.Max(1, AutoFitSampleSize);
        var sample = rows.Count > sampleSize ? rows.GetRange(0, sampleSize) : rows;
        var measured = await MeasureColumnContentWidthsAsync(targets, rowsAreView ? rows : null);
        var changes = ColumnAutoFit.ComputeBestFit(
            BuildAutoFitTargets(targets, sample), measured, AutoFitMinWidth, AutoFitMaxWidth, _autoFitCeilingPx, AutoFitWidthScale);
        if (changes.Count == 0)
        {
            if (persist)
                foreach (var target in targets)
                    RememberUserColumnWidth(target);
            if (forceStateRender)
            {
                if (persist)
                {
                    await SaveGridSettingsAsync();
                    await FireLayoutChangedAsync();
                }
                await InvokeAsync(StateHasChanged);
            }
            return;
        }

        HashSet<GridColumn>? cancelled = null;
        foreach (var change in changes)
        {
            var col = targets[change.Index];
            var old = change.OldWidth;
            var width = change.NewWidth;
            if (persist && EventsRef?.ColumnResizing.HasDelegate == true)
            {
                var resizing = new ResizeEventArgs { Field = col.Field, OldWidth = old, NewWidth = width };
                await EventsRef.ColumnResizing.InvokeAsync(resizing);
                if (resizing.Cancel)
                {
                    (cancelled ??= new()).Add(col);
                    continue;
                }
            }
            col.RuntimeWidth = width;

            if (persist && EventsRef?.ColumnResized.HasDelegate == true)
            {
                await EventsRef.ColumnResized.InvokeAsync(
                    new ResizeEventArgs { Field = col.Field, OldWidth = old, NewWidth = width });
            }
        }

        if (persist)
        {
            // A fit the user asked for (header menu, grip double-click) sizes these columns as the user's;
            // a column whose resize the host refused keeps the width it had, which is not.
            foreach (var target in targets)
                if (cancelled == null || !cancelled.Contains(target))
                    RememberUserColumnWidth(target);
            await SaveGridSettingsAsync();
            await FireLayoutChangedAsync();
        }
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>What the shared engine needs to know about each column. The sample texts
    /// are read lazily — only when the DOM measurement is unavailable.</summary>
    private List<ColumnAutoFitTarget> BuildAutoFitTargets(List<GridColumn> columns, IReadOnlyList<TValue>? sample)
        => columns.Select(col =>
        {
            var isGroupedIndent = AllowGrouping && HideGroupedColumns && IsColumnGrouped(col);
            return new ColumnAutoFitTarget
            {
                Field = col.Field ?? "",
                HeaderText = HeaderColumnDisplay(col),
                CurrentWidth = GetColumnWidthPx(col),
                MinWidth = col.MinWidth,
                MaxWidth = col.MaxWidth,
                AllowAutoFit = col.AllowAutoFit,
                IsNumeric = col.Type == ColumnType.Number,
                SampleTexts = sample == null || isGroupedIndent
                    ? null
                    : () => sample.Select(item => GetCellDisplayValue(item, col)),
                HeaderAllowancePx = ModernHeaderAllowancePx(col),
            };
        }).ToList();

    /// <summary>Rows to estimate from when the DOM measurement is unavailable — taken
    /// from the rendered view (sorted, filtered, current page), not the raw DataSource.
    /// An every-row fit reads one row past the sample, to learn whether the sample covers
    /// the view. <paramref name="isView"/> is false when the view could not be read and
    /// the raw DataSource stands in.</summary>
    private List<TValue> BuildAutoFitRows(out bool isView)
    {
        var sampleSize = Math.Max(1, AutoFitSampleSize);
        // int.MaxValue (every row) must not wrap round to a negative Take.
        var take = AutoFitEveryRow && sampleSize < int.MaxValue ? sampleSize + 1 : sampleSize;
        try
        {
            var rows = PagedData.Take(take).ToList();
            isView = true;
            return rows;
        }
        catch (Exception)
        {
            isView = false;
            return (DataSource?.Take(sampleSize).ToList()) ?? new List<TValue>();
        }
    }

    private double _autoFitCeilingPx = 2000;
    // The scroll area's width the last measurement reported: -1 when the browser did not measure (no DOM
    // measurement, no field, the module unavailable), 0 when it measured a grid that is not laid out.
    private double _autoFitMeasuredContainerPx = -1;

    private async Task<Dictionary<string, double>?> MeasureColumnContentWidthsAsync(
        List<GridColumn> columns, IReadOnlyList<TValue>? view)
    {
        _autoFitMeasuredContainerPx = -1;
        if (!AutoFitUseDomMeasurement)
            return null;

        var fields = columns
            .Select(c => c.Field)
            .Where(f => !string.IsNullOrEmpty(f))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (fields.Length == 0)
            return null;

        try
        {
            _gridJsModule ??= await ImportGridJsModuleAsync();
        }
        catch (Exception)
        {
            // Prerendering, a disposed circuit, or a grid that isn't laid out yet.
            // EstimateColumnWidth covers every one of those.
            return null;
        }
        _autoFitMeasuredContainerPx = 0;
        var modern = _activeGridTheme == GridTheme.Modern;
        var measured = await ColumnAutoFit.MeasureAsync(_gridJsModule, _gridHostElement, fields, AutoFitSampleSize,
            modern ? ColumnAutoFitDomOptions.GridModern : ColumnAutoFitDomOptions.Grid, containerPx => _autoFitCeilingPx = containerPx,
            BuildEveryRowAutoFitTexts(columns, view), containerPx => _autoFitMeasuredContainerPx = containerPx);
        if (modern && measured != null)
            AddModernUnsortedSortArrowRoom(measured, columns);
        return measured;
    }

    /// <summary>When the host sets <see cref="AutoFitEveryRow"/> and its
    /// <see cref="AutoFitSampleSize"/> covers every row in view (VB6 AutoResize over the whole
    /// loaded sheet), the rows the grid does not render (row virtualization keeps only a window
    /// in the DOM) still count: each plain-text column sends its longest display texts for the
    /// browser to measure in that column's cell font. Otherwise null: the browser measures
    /// the rendered rows around the viewport only. <paramref name="view"/> is the fit's rows,
    /// read from the view with one row past the sample.</summary>
    private Dictionary<string, string[]>? BuildEveryRowAutoFitTexts(List<GridColumn> columns, IReadOnlyList<TValue>? view)
    {
        var includeGroupedSample = _groupDescriptors.Count > 0;
        if ((!AutoFitEveryRow && !includeGroupedSample) || view == null)
            return null;

        var sampleSize = Math.Max(1, AutoFitSampleSize);
        if (view.Count == 0 || (AutoFitEveryRow && !includeGroupedSample && view.Count > sampleSize))
            return null;
        var useAllRows = AutoFitEveryRow && view.Count <= sampleSize;
        var sourceRows = useAllRows ? view : view.Take(sampleSize);
        try
        {
            var texts = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var col in columns)
            {
                if (string.IsNullOrEmpty(col.Field) || texts.ContainsKey(col.Field) || !IsPlainTextAutoFitColumn(col))
                    continue;
                if (AllowGrouping && HideGroupedColumns && IsColumnGrouped(col))
                    continue;
                // GetCellDisplayValue, not the render cache: rows outside the window are not
                // being rendered and should not fill the display-value cache.
                var longest = ColumnAutoFit.LongestTexts(sourceRows.Select(item => GetCellDisplayValue(item, col)));
                if (longest.Length > 0)
                    texts[col.Field] = longest;
            }
            return texts.Count > 0 ? texts : null;
        }
        catch (Exception)
        {
            // A data error on a row the grid has not rendered: measure the rendered rows only.
            return null;
        }
    }

    /// <summary>A column whose cells show their display text and nothing else (no template,
    /// command buttons or checkbox), so a text's measured width is the cell's content width.</summary>
    private static bool IsPlainTextAutoFitColumn(GridColumn col)
        => col.EffectiveTemplate == null
           && (col.Commands == null || col.Commands.Count == 0)
           && col.Type != ColumnType.CheckBox;

    private string ResolveExportTitle(string fallback)
    {
        if (!string.IsNullOrWhiteSpace(Title))
            return Title.Trim();

        if (!string.IsNullOrWhiteSpace(Data))
            return Data.Trim();

        if (!string.IsNullOrWhiteSpace(Id))
            return Id.Trim();

        return string.IsNullOrWhiteSpace(fallback) ? "Export" : fallback.Trim();
    }

    /// <summary>Export all filtered/sorted grid data in the requested format and prompt for a save location when supported.</summary>
    public async Task ExportAsync(
        GridExportFormat format,
        string? fileName = null,
        string title = "Export",
        GridPdfPrintOptions? pdfOptions = null,
        bool showCompletionStatus = true)
    {
        var table = await BuildExportTableAsync(ResolveExportTitle(title));
        var result = GridExporter.ExportWithEncoding(
            table,
            format,
            DelimitedExportEncoding,
            fileName,
            pdfOptions);
        var saveResult = await GridExporter.SaveAsync(JsRuntime, result);
        if (!string.Equals(saveResult, "cancelled", StringComparison.OrdinalIgnoreCase))
            LogGridAction("Exported", format.ToString(), $"{table.Rows.Count} rows");
        if (showCompletionStatus)
            await ShowExportResultAsync(table.Rows.Count, saveResult);
    }

    private async Task ShowExportResultAsync(int rowCount, string? result)
    {
        if (string.Equals(result, "cancelled", StringComparison.OrdinalIgnoreCase))
            return;

        if (string.Equals(result, "unavailable", StringComparison.OrdinalIgnoreCase))
        {
            await ShowExportStatusAsync("Export could not open the file save dialog.");
            return;
        }

        await ShowExportCompletedAsync(rowCount);
    }

    private async Task ShowExportCompletedAsync(int rowCount)
    {
        await ShowExportStatusAsync(FormatExportCompletedMessage(rowCount), delayBeforeShow: 150);
    }

    private async Task ShowExportStatusAsync(string message, int delayBeforeShow = 0)
    {
        if (delayBeforeShow > 0)
            await Task.Delay(delayBeforeShow);

        var generation = ++_exportStatusGeneration;
        _exportStatusMessage = message;
        await InvokeAsync(StateHasChanged);
        _ = ClearExportStatusAfterDelayAsync(generation);
    }

    private static string FormatExportCompletedMessage(int rowCount)
    {
        var formattedCount = rowCount.ToString("N0", CultureInfo.CurrentCulture);
        return rowCount == 1
            ? "1 row exported successfully."
            : $"{formattedCount} rows exported successfully.";
    }

    private async Task ClearExportStatusAfterDelayAsync(int generation)
    {
        try
        {
            await Task.Delay(2500);
            if (generation != _exportStatusGeneration)
                return;

            _exportStatusMessage = null;
            await InvokeAsync(StateHasChanged);
        }
        catch
        {
            // Transient feedback should never affect the export operation.
        }
    }

    /// <summary>Create export bytes for all filtered/sorted grid data without triggering a browser download.</summary>
    public GridExportResult CreateExport(
        GridExportFormat format,
        string? fileName = null,
        string title = "Export",
        GridPdfPrintOptions? pdfOptions = null)
    {
        var table = BuildExportTable(ResolveExportTitle(title));
        return GridExporter.ExportWithEncoding(
            table,
            format,
            DelimitedExportEncoding,
            fileName,
            pdfOptions);
    }

    /// <summary>Export grid data to CSV and trigger browser download.</summary>
    public Task ExportToCsvAsync(string? fileName = null) =>
        ExportAsync(GridExportFormat.Csv, fileName);

    /// <summary>Export grid data to tab-delimited text and trigger browser download.</summary>
    public Task ExportToTsvAsync(string? fileName = null) =>
        ExportAsync(GridExportFormat.Tsv, fileName);

    /// <summary>Export grid data to a real Excel workbook (.xlsx) and trigger browser download.</summary>
    public Task ExportToXlsxAsync(string? fileName = null) =>
        ExportAsync(GridExportFormat.Xlsx, fileName);

    /// <summary>Compatibility alias for existing callers that expect Excel-compatible .xls output.</summary>
    public Task ExportToExcelAsync(string? fileName = null) =>
        ExportToXlsAsync(fileName);

    /// <summary>Export grid data to Excel-compatible HTML (.xls) and trigger browser download.</summary>
    public Task ExportToXlsAsync(string? fileName = null) =>
        ExportAsync(GridExportFormat.Xls, fileName);

    /// <summary>Export grid data to HTML and trigger browser download.</summary>
    public Task ExportToHtmlAsync(string? fileName = null) =>
        ExportAsync(GridExportFormat.Html, fileName);

    /// <summary>Export grid data to JSON and trigger browser download.</summary>
    public Task ExportToJsonAsync(string? fileName = null) =>
        ExportAsync(GridExportFormat.Json, fileName);

    /// <summary>Export grid data to a PDF file and trigger browser download.</summary>
    public Task ExportToPdfAsync(string title = "Export") =>
        ExportAsync(GridExportFormat.Pdf, null, title);

    /// <summary>Export grid data to a PDF file with an explicit file name and title.</summary>
    public Task ExportToPdfAsync(string fileName, string title) =>
        ExportAsync(GridExportFormat.Pdf, fileName, title);

    /// <summary>Export grid data to a PDF file with print-layout options.</summary>
    public Task ExportToPdfAsync(
        string fileName,
        string title,
        GridPdfPrintOptions? pdfOptions,
        bool showCompletionStatus = true) =>
        ExportAsync(GridExportFormat.Pdf, fileName, title, pdfOptions, showCompletionStatus);

    /// <summary>Export grid data to a PDF file with an explicit file name and title.</summary>
    public Task ExportToPdfFileAsync(string fileName = "export.pdf", string title = "Export") =>
        ExportAsync(GridExportFormat.Pdf, fileName, title);

    private GridExportTable BuildExportTable(string title)
    {
        if (_pivotMode && _pivotControlRef != null)
        {
            var pivotTable = _pivotControlRef.CreateExportTable(title);
            if (pivotTable.Columns.Count > 0 || pivotTable.Rows.Count > 0)
                return pivotTable;
        }

        return BuildGridExportTable(title);
    }

    private GridExportTable BuildGridExportTable(string title)
        => BuildGridExportTable(title, SortedData.ToList(), providerAggregates: null);

    private GridExportTable BuildGridExportTable(
        string title,
        IReadOnlyList<TValue> items,
        IReadOnlyDictionary<string, object?>? providerAggregates)
    {
        var table = new GridExportTable
        {
            Title = title,
            SheetName = title
        };

        var cols = VisibleColumns.ToList();
        foreach (var col in cols)
        {
            var width = GetColumnWidthPx(col);
            table.Columns.Add(new GridExportColumn(
                HeaderColumnDisplay(col),
                format: col.Format,
                textAlign: col.ResolvedTextAlign,
                width: width > 0 ? width : null,
                printCellIcon: col.PrintCellIcon)
            {
                Field = col.Field,
                Formula = col.Formula
            });
        }

        // Local mode supplies all filtered+sorted data. Provider export-all
        // supplies pages for a stable query snapshot; legacy provider mode
        // continues to supply only its loaded window.
        for (var rowIndex = 0; rowIndex < items.Count; rowIndex++)
        {
            var item = items[rowIndex];
            var exportRow = new GridExportRow(cols.Select(col => GetCellExportValue(item, col)));
            exportRow.XlsxValues.AddRange(cols.Select(col => GetCellXlsxValue(item, col)));
            if (RowExportStyleSelector != null)
            {
                var rowStyle = RowExportStyleSelector(item, rowIndex);
                if (rowStyle != null)
                {
                    exportRow.ForeColorHex = rowStyle.ForeColorHex;
                    exportRow.BackColorHex = rowStyle.BackColorHex;
                    if (rowStyle.Bold.HasValue)
                        exportRow.IsBold = rowStyle.Bold.Value;
                    if (rowStyle.Italic.HasValue)
                        exportRow.IsItalic = rowStyle.Italic.Value;
                    if (rowStyle.Strikethrough.HasValue)
                        exportRow.IsStrikethrough = rowStyle.Strikethrough.Value;
                }
            }

            if (CellExportStyleSelector != null)
            {
                foreach (var col in cols)
                    exportRow.CellStyles.Add(CellExportStyleSelector(item, col.Field, rowIndex));
            }

            table.Rows.Add(exportRow);
        }

        AddExportTotalRows(table, cols, items, providerAggregates);
        return table;
    }

    private void AddExportTotalRows(
        GridExportTable table,
        IReadOnlyList<GridColumn> cols,
        IReadOnlyList<TValue> items,
        IReadOnlyDictionary<string, object?>? providerAggregates = null)
    {
        if (!IncludeTotalsInExport || AggregateRows is not { Count: > 0 } || items.Count == 0)
            return;

        var footerRows = AggregateRows.Where(row => row.ShowInFooter).ToList();
        if (footerRows.Count == 0)
            return;

        var footerAggs = providerAggregates ?? ComputeAggregates(items);
        foreach (var aggRow in footerRows)
        {
            var values = new object?[cols.Count];
            var xlsxValues = new object?[cols.Count];
            var xlsxFormats = new string?[cols.Count];
            for (var colIndex = 0; colIndex < cols.Count; colIndex++)
            {
                var col = cols[colIndex];
                var aggCol = aggRow.Columns.FirstOrDefault(a => string.Equals(a.Field, col.Field, StringComparison.OrdinalIgnoreCase));
                if (aggCol == null)
                    continue;

                var key = $"{aggCol.Field}_{aggCol.Type}";
                footerAggs.TryGetValue(key, out var val);
                values[colIndex] = FormatAggregateValue(aggCol, val);
                xlsxValues[colIndex] = val;
                xlsxFormats[colIndex] = aggCol.Format ?? col.Format;
            }

            var exportRow = new GridExportRow(values, isBold: true)
            {
                UseColumnFormulas = false
            };
            exportRow.XlsxValues.AddRange(xlsxValues);
            exportRow.XlsxFormats.AddRange(xlsxFormats);
            table.Rows.Add(exportRow);
        }
    }

    private async Task EnsureTrailingNewRowIfNeededAsync()
    {
        if (!EnsureTrailingNewRow
            || _ensuringTrailingNewRow
            || EditSettingsRef?.AllowAdding != true
            || DataSource is not IList<TValue> list
            || Columns.Count == 0)
            return;

        if (_deferredTrailingNewRowEnsureRequested
            && _batchEditItem != null
            && !string.IsNullOrWhiteSpace(_batchEditField))
            return;

        if (_hasTrailingNewRowItem)
        {
            var markerIndex = FindTrailingNewRowIndex(list);
            if (markerIndex >= 0)
            {
                if (!IsTrackedTrailingNewRowStillBlank(list[markerIndex]))
                {
                    ClearTrailingNewRowMarker();
                }
                else
                {
                    if (markerIndex != list.Count - 1)
                    {
                        var marker = list[markerIndex];
                        PreserveRowWindowOnNextListChange(marker);
                        list.RemoveAt(markerIndex);
                        list.Add(marker);
                        SyncDataSourceChangeTrackers();
                        await InvokeAsync(StateHasChanged);
                    }

                    return;
                }
            }

            ClearTrailingNewRowMarker();
        }

        var row = CreateNewItem();
        if (row is null)
            return;

        _ensuringTrailingNewRow = true;
        try
        {
            PreserveRowWindowOnNextListChange(row);
            await AppendRowAsync(row, beginEdit: false);
            TrackTrailingNewRow(row);
            SyncDataSourceChangeTrackers();
        }
        finally
        {
            _ensuringTrailingNewRow = false;
        }
    }

    private bool IsTrackedTrailingNewRowStillBlank(TValue row)
    {
        if (IsTrailingNewRow == null)
            return true;

        try
        {
            return IsTrailingNewRow(row);
        }
        catch
        {
            return true;
        }
    }

    private int FindTrailingNewRowIndex(IList<TValue> list)
    {
        if (!_hasTrailingNewRowItem)
            return -1;

        for (var i = 0; i < list.Count; i++)
        {
            if (EqualityComparer<TValue>.Default.Equals(list[i], _trailingNewRowItem!))
                return i;
        }

        return -1;
    }

    private void TrackTrailingNewRow(TValue row)
    {
        _trailingNewRowItem = row;
        _hasTrailingNewRowItem = true;
    }

    private void ClearTrailingNewRowMarker()
    {
        _trailingNewRowItem = default;
        _hasTrailingNewRowItem = false;
    }

    private IList<TValue> GetMutableDataSource()
    {
        if (DataSource is IList<TValue> list)
            return list;

        throw new InvalidOperationException(
            $"{GetType().Name} row insertion requires a mutable DataSource that implements IList<{typeof(TValue).Name}>.");
    }

    private async Task BeginEditFirstProgrammaticCellAsync(TValue row)
    {
        var rowIndex = ResolveRowIndex(row, -1);
        if (rowIndex < 0)
        {
            await InvokeAsync(StateHasChanged);
            return;
        }

        if (IsPagingActive && _pageState.PageSize > 0)
        {
            var targetPage = (rowIndex / _pageState.PageSize) + 1;
            if (targetPage != _pageState.CurrentPage)
                await GoToPage(targetPage);
        }

        var columns = VisibleColumns.ToList();
        for (var cellIndex = 0; cellIndex < columns.Count; cellIndex++)
        {
            var column = columns[cellIndex];
            if (!IsKeyboardEditTargetColumn(column))
                continue;

            if (!await TryActivateKeyboardEditTargetAsync(row, rowIndex, cellIndex, column, scrollIntoView: true))
                continue;

            if (_batchEditItem != null
                && string.Equals(_batchEditField, column.Field, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (CanToggleCheckboxColumn(column)
                || column.ShowEditButton
                || column.EffectiveTemplate != null
                || column.Commands is { Count: > 0 })
            {
                SyncDataSourceChangeTrackers();
                return;
            }
        }

        await InvokeAsync(StateHasChanged);
    }

    private async Task SelectProgrammaticCellAsync(TValue item, string field)
    {
        var rowIndex = ResolveRowIndex(item, -1);
        if (rowIndex < 0)
            return;

        var visibleColumns = VisibleColumns.ToList();
        var cellIndex = visibleColumns.FindIndex(column =>
            string.Equals(column.Field, field, StringComparison.OrdinalIgnoreCase));
        if (cellIndex < 0 || !IsCellSelectable(item, visibleColumns[cellIndex]))
            return;

        // With selection off the grid keeps only its cursor: the active cell
        // moves (edit cue, arrow origin) but nothing joins the selection and no
        // selection event fires, so a view-only grid never reports a row it
        // does not show as selected.
        if (!AllowSelection)
        {
            _lastSelectedItem = item;
            _lastSelectedRowIndex = rowIndex;
            _activeCell = (rowIndex, cellIndex);
            _lastSelectedCell = (rowIndex, cellIndex);
            return;
        }

        // Keyboard navigation funnels here — honor the RowSelecting veto the
        // same way the mouse path (SelectRow) does, or a consumer's cancel
        // (e.g. an unsaved-changes prompt) can never stop an arrow-key move.
        if (!_selectedItems.Contains(item)
            && SelectionSettingsRef?.Mode != SelectionMode.Cell
            && EventsRef?.RowSelecting.HasDelegate == true)
        {
            var selectingArgs = new RowSelectEventArgs<TValue> { Data = item, RowIndex = rowIndex };
            await EventsRef.RowSelecting.InvokeAsync(selectingArgs);
            if (selectingArgs.Cancel)
                return;
        }

        _selectedItems.Clear();
        if (SelectionSettingsRef?.Mode != SelectionMode.Cell)
            _selectedItems.Add(item);
        _lastSelectedItem = item;
        _lastSelectedRowIndex = rowIndex;

        _selectedCells.Clear();
        if (SelectionSettingsRef?.Mode == SelectionMode.Cell)
            _selectedCells.Add((rowIndex, cellIndex));
        _activeCell = (rowIndex, cellIndex);
        _lastSelectedCell = (rowIndex, cellIndex);

        if (EventsRef?.CellSelected.HasDelegate == true)
        {
            var value = GetPropertyValue(item, field);
            await EventsRef.CellSelected.InvokeAsync(new CellSelectEventArgs<TValue>
            {
                Data = item,
                RowIndex = rowIndex,
                CellIndex = cellIndex,
                CurrentValue = value
            });
        }

        if (SelectionSettingsRef?.Mode != SelectionMode.Cell
            && EventsRef?.RowSelected.HasDelegate == true)
        {
            await EventsRef.RowSelected.InvokeAsync(new RowSelectEventArgs<TValue>
            {
                Data = item,
                RowIndex = rowIndex
            });
        }

        await NotifySelectionChangedAsync(GridSelectionChangeSource.Programmatic);
    }

    public async Task EndEditAsync()
    {
        if (_typeAheadBuffer.Length > 0)
        {
            if (BatchEditBehavior == GridBatchEditBehavior.SingleCell)
                await CommitPendingSingleCellTypeAheadAsync();
            else
                await CommitPendingRowSelectionTypeAheadAsync();
        }
        else
        {
            await SynchronizeClientBufferedBatchEditorValueAsync();
            if (!await CommitBatchEdit())
                return;
        }
        if (_isEditing)
            await SaveEdit();
        await InvokeAsync(StateHasChanged);
    }

    public async Task ExpandAllGroupAsync()
    {
        _expandAllGroups = true;
        _allGroupsCollapsed = false;
        _collapsedGroupPaths.Clear();
        await InvokeAsync(StateHasChanged);
        await NotifyGridStateChangedAsync(GridStateChangeKind.Expansion);
    }

    /// <summary>
    /// Bring a row into view AND open one of its cells in edit mode — the
    /// programmatic equivalent of a single click on that cell. Used by hosts
    /// after adding a "New" row so the new (often off-screen, bottom-of-list)
    /// row scrolls into view with the cursor already in the given column.
    ///
    /// Pure Blazor: the row is paged to if needed, the cell enters batch edit
    /// via the same path as a mouse click, and the post-render focus uses
    /// <c>FocusAsync(preventScroll:false)</c> so the browser scrolls it into
    /// view natively — NO JavaScript scrollIntoView. The sticky column header
    /// (CSS) stays visible through the scroll.
    ///
    /// Requires Batch edit mode (EditSettingsRef.Mode = EditMode.Batch) and an
    /// editable, non-primary-key column. Honors the same per-row/column veto as
    /// a click (OnCellEdit Cancel). No-op if the row/field can't be resolved or
    /// the column isn't editable.
    /// </summary>
    public async Task BeginEditCellAsync(TValue row, string field)
    {
        if (row == null || string.IsNullOrEmpty(field)) return;

        var col = VisibleColumns.FirstOrDefault(
            c => string.Equals(c.Field, field, StringComparison.OrdinalIgnoreCase));
        if (col == null || !col.AllowEditing || col.IsPrimaryKey) return;

        var rowIndex = ResolveRowIndex(row, -1);
        if (rowIndex < 0) return;

        // Page the row onto the visible page when paging is on, so the edit
        // cell actually renders (PagedData only emits the current page).
        if (IsPagingActive && _pageState.PageSize > 0)
        {
            var targetPage = (rowIndex / _pageState.PageSize) + 1;
            if (targetPage != _pageState.CurrentPage)
                await GoToPage(targetPage);
        }

        await SelectProgrammaticCellAsync(row, col.Field);

        // Focusing the editor scrolls it into view only when the row is rendered.
        // With row windowing a row outside the rendered window has no editor yet,
        // so ask for the active cell to be revealed: that moves the window to the
        // row, and the editor takes the focus as soon as it mounts. Not when the
        // selection was refused and the active cell stayed where it was.
        if (_activeCell.HasValue && _activeCell.Value.RowIndex == rowIndex)
            _pendingActiveCellScrollIntoView = true;

        if (CanToggleCheckboxColumn(col))
        {
            await FocusGridHostAsync();
            SyncDataSourceChangeTrackers();
            await InvokeAsync(StateHasChanged);
            return;
        }

        await StartBatchEdit(row, rowIndex, col);

        // StartBatchEdit arms the post-render focus; upgrade it to scroll the
        // freshly-shown row into view (a new bottom row is usually off-screen).
        // If StartBatchEdit vetoed (e.g. OnCellEdit Cancel), _batchEditField is
        // null and we must not force a stale focus/scroll.
        if (_pendingBatchEditFocus && _batchEditField == col.Field)
            _pendingBatchEditScrollIntoView = true;

        // Re-baseline the data-source change trackers to the CURRENT DataSource.
        // Programmatic edit typically follows a host "add new row" (DataSource
        // count just grew). Without this, the next OnParametersSet sees a changed
        // signature and runs ClearSelectionIfDataSourceChanged →
        // ClearTransientSelectionState, which would wipe the edit/scroll just
        // armed — a render-order race. Capturing the new signature here makes the
        // begin-edit deterministic regardless of when the host called
        // StateHasChanged relative to adding the row.
        SyncDataSourceChangeTrackers();

        await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Snapshot the current DataSource into the filter/selection change-trackers
    /// so a pending add/remove the host just made won't be re-detected as a
    /// "data source changed" on the next OnParametersSet (which would clear
    /// transient selection / batch-edit state). Used by BeginEditCellAsync after
    /// a host adds a row and immediately starts editing it.
    /// </summary>
    private void SyncDataSourceChangeTrackers()
    {
        _lastSelectionDataSource = DataSource;
        _lastSelectionDataSourceSignature = ComputeSelectionDataSourceSignature();
        _selectionDataSourceCaptured = true;
        _lastFilterDataSource = DataSource;
        _filterDataSourceCaptured = true;
    }

    /// <summary>
    /// Scroll a cell into view by (column, row) index — pure Blazor, no JS.
    /// Implemented by entering edit on the cell (which focuses its input with
    /// preventScroll:false, scrolling it on screen). For the common "new row"
    /// case prefer <see cref="BeginEditCellAsync"/>, which is field-based and
    /// doesn't depend on the caller knowing the rendered column index.
    /// rowIndex is the index into the underlying data source; columnIndex is
    /// into the VISIBLE columns in display order.
    /// </summary>
    public async Task ScrollIntoViewAsync(int columnIndex, int rowIndex)
    {
        var visibleCols = VisibleColumns.ToList();
        if (columnIndex < 0 || columnIndex >= visibleCols.Count) return;

        var item = GetItemAtResolvedRowIndex(rowIndex);
        if (item == null) return;

        await BeginEditCellAsync(item, visibleCols[columnIndex].Field);
    }

    public Task<object?> GetCellValueByIndexAsync(int rowIndex, int columnIndex)
    {
        var data = DataSource?.ToList() ?? [];
        if (rowIndex < 0 || rowIndex >= data.Count)
        {
            return Task.FromResult<object?>(null);
        }

        var columns = Columns;
        if (columnIndex < 0 || columnIndex >= columns.Count)
        {
            return Task.FromResult<object?>(null);
        }

        var field = columns[columnIndex].Field;
        var item = data[rowIndex];
        return Task.FromResult(GetPropertyValue(item, field));
    }

    public Task UpdateCellAsync(int rowIndex, string field, object? value)
    {
        var data = DataSource as IList<TValue> ?? DataSource?.ToList();
        if (data == null || rowIndex < 0 || rowIndex >= data.Count)
        {
            return Task.CompletedTask;
        }

        var item = data[rowIndex];
        if (item == null)
        {
            return Task.CompletedTask;
        }

        if (!SetPropertyObjectValue(item, field, value))
        {
            return Task.CompletedTask;
        }

        return InvokeAsync(StateHasChanged);
    }

    public async ValueTask DisposeAsync()
    {
        // Never leave a host awaiting EndUpdateAsync on a dead circuit, and
        // never let a leaked BeginUpdate depth outlive the component.
        _columnUpdateDepth = 0;
        _columnUpdateFlushTcs?.TrySetResult();
        _columnUpdateFlushTcs = null;

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;

        DisposeFilteringState();
        DisposeRowValidationContext();

        DisposeItemsProviderState();
        DisposeProviderExportState();

        try
        {
            // First, so it reaches the browser before the grid's DOM is removed. Its
            // document-level listeners would otherwise keep this grid alive (the JS side
            // also removes them itself once the grid is disconnected).
            if (_instantFeedbackRegistered && _gridJsModule != null)
            {
                _instantFeedbackRegistered = false;
                await _gridJsModule.InvokeVoidAsync("unregisterGridInstantSelectionFeedback", _gridHostElement);
            }
            if (_headerDragPreviewRegistered && _gridJsModule != null)
            {
                await _gridJsModule.InvokeVoidAsync("unregisterHeaderDragPreview", _gridHostElement);
            }
            if (_rowDragSelectionAutoScrollRegistered && _gridJsModule != null)
            {
                await _gridJsModule.InvokeVoidAsync("unregisterRowDragSelectionAutoScroll", _gridHostElement);
            }
            if (_gridKeyboardTrapRegistered && _gridJsModule != null)
            {
                await _gridJsModule.InvokeVoidAsync("unregisterGridKeyboardTrap", _gridHostElement);
            }
            if (_gridScrollSyncRegistered && _gridJsModule != null)
            {
                await _gridJsModule.InvokeVoidAsync("unregisterGridScrollSync", _gridHostElement);
            }
            if (_scrollbarActivityRegistered && _gridJsModule != null)
            {
                await _gridJsModule.InvokeVoidAsync("unregisterScrollbarActivity", _gridHostElement);
            }
            if (_gridResizeCaptureRegistered && _gridJsModule != null)
            {
                await _gridJsModule.InvokeVoidAsync("unregisterGridResizeCapture", _gridHostElement);
            }
            if (_windowScrollRegistered && _gridJsModule != null)
            {
                await _gridJsModule.InvokeVoidAsync("unregisterGridWindowScroll", _scrollElement);
            }
            await DisposeGridColumnWindowAsync();
            if (_activeCellScrollSyncRegistered && _gridJsModule != null)
            {
                await _gridJsModule.InvokeVoidAsync("unregisterActiveCellScrollSync", _gridHostElement);
            }
            if (_pageWidthObserverRegistered && _gridJsModule != null)
            {
                await _gridJsModule.InvokeVoidAsync("unregisterGridPageWidthObserver", _gridHostElement);
            }
        }
        catch (Exception)
        {
            // Best-effort teardown.
        }

        _headerDragPreviewRegistered = false;
        _rowDragSelectionAutoScrollRegistered = false;
        _gridKeyboardTrapRegistered = false;
        _gridScrollSyncRegistered = false;
        _scrollbarActivityRegistered = false;
        _gridResizeCaptureRegistered = false;
        _windowScrollRegistered = false;
        _columnWindowScrollRegistered = false;
        _activeCellScrollSyncRegistered = false;
        _pageWidthObserverRegistered = false;

        if (_gridJsModule != null)
        {
            try
            {
                await _gridJsModule.DisposeAsync();
            }
            catch (Exception)
            {
                // Best-effort teardown.
            }
            _gridJsModule = null;
        }
        _gridJsModuleImport = null;
        _gridInteropInit = null;

        _gridDotNetRef?.Dispose();
        _gridDotNetRef = null;

        _windowSelfRef?.Dispose();
        _windowSelfRef = null;
    }
}
