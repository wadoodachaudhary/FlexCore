namespace Fx.ControlKit.Grid;

public enum ColumnType
{
    Text,
    Password,
    Number,
    Date,
    Boolean,
    CheckBox
}

public enum TextAlign
{
    Left,
    Center,
    Right
}

public enum SortDirection
{
    Ascending,
    Descending
}

public enum FrozenColumnPosition
{
    Left,
    Right
}

public enum FilterType
{
    FilterBar,
    Menu,
    CheckBox
}

public enum TextFilterOperator
{
    ChooseOne,
    Equals,
    DoesNotEqual,
    BeginsWith,
    DoesNotBeginWith,
    EndsWith,
    DoesNotEndWith,
    Contains,
    DoesNotContain,
    GreaterThan,
    GreaterThanOrEqual,
    LessThan,
    LessThanOrEqual,
    IsEmpty,
    IsNotEmpty
}

public enum BlankRowFilterMode
{
    All,
    BlanksOnly,
    NonBlanksOnly
}

public enum EditMode
{
    Inline,
    Dialog,
    Batch
}

public enum GridBatchEditBehavior
{
    MultiRow,
    SingleCell
}

public enum SelectionType
{
    Single,
    Multiple
}

public enum GridMultiSelectBehavior
{
    FullMultiSelect,
    VBMultiSelect
}

public enum SelectionMode
{
    Row,
    Cell
}

public enum GridPerformanceMode
{
    ServerBaseline,
    ServerOptimized,
    ClientPreview,
    ClientPreviewAndServerOptimized
}

/// <summary>Controls whether Tab stays within the grid or is delegated to an enclosing PageControl.</summary>
public enum GridTabNavigationMode
{
    /// <summary>
    /// Tab moves right and wraps to the first column of the next row;
    /// Shift+Tab moves left and wraps to the last column of the previous row.
    /// </summary>
    WrapRows,
    /// <summary>Tab and Shift+Tab are left to an enclosing PageControl navigation graph.</summary>
    PageControl,
    /// <summary>
    /// Tab wraps within the grid until it reaches a terminal cell, then leaves for the
    /// previous page node, Tab on the last navigable cell of the last row moves
    /// to the next one. Without an enclosing PageControl graph this behaves as
    /// <see cref="WrapRows"/>.
    /// </summary>
    WrapRowsUntilEdge
}

public enum ClipMode
{
    Clip,
    Ellipsis,
    EllipsisWithTooltip
}

public enum GridLines
{
    Default,
    Both,
    Horizontal,
    Vertical,
    None
}

public enum GridWidthMode
{
    /// <summary>Table keeps at least the grid host width; this is the existing full-width behavior.</summary>
    FillAvailable,
    /// <summary>Grid host and table size to the sum of visible column widths, up to the parent width.</summary>
    FitColumns
}

public enum GridRowSelectorHandleShape
{
    HalfButton,
    Button,
    CheckBox,
    /// <summary>Passive VB6-style fixed strip: no button, no click — purely
    /// the grey row-header look (VSFlexGrid FixedCols=1).</summary>
    Flat
}

public enum GridTheme
{
    Default = 0,
    [Obsolete("Use Default.")]
    HomeFront = Default,
    Vb6Windows,
    ExcelLightBlue,
    ExcelLightGreen,
    ExcelLightOrange,
    ExcelMediumBlue,
    ExcelMediumGreen,
    ExcelDarkSlate,
    /// <summary>Page font at 13 px, roomy rows, light borders, rounded corners and chevron expanders.</summary>
    Modern
}

public enum NewRowPosition
{
    Top,
    Bottom
}

/// <summary>
/// Visual style of the expand/collapse icon shown on grouped-column header
/// rows. Project default is <see cref="PlusMinus"/> — a small bordered
/// "+" / "−" box like the VB6 tree (and Windows Explorer). Use
/// <see cref="Triangle"/> for the chevron-style ▶ / ▼ glyphs that older
/// Blazor grids favour.
/// </summary>
public enum GroupExpandIconStyle
{
    /// <summary>Bordered "+" (collapsed) / "−" (expanded) box. Project default.</summary>
    PlusMinus,
    /// <summary>Right-pointing "▶" (collapsed) / down-pointing "▼" (expanded) chevrons.</summary>
    Triangle
}

public enum TreeGridHeaderIconKind
{
    None,
    ExpandAll,
    CollapseAll
}

public enum AggregateType
{
    Sum,
    Average,
    Count,
    Min,
    Max
}

public enum GridFilterMode
{
    None,
    Simple,
    SimpleWithMenu,
    Advanced,
    CheckBoxList,
    Excel
}

public enum GridDensity
{
    Default,
    Compact
}

public enum GridExpandMode
{
    Single,
    Multiple
}

public enum LogicalFilterOperator
{
    And,
    Or
}

public enum GridFilterOperator
{
    Equals,
    NotEquals,
    LessThan,
    LessThanOrEquals,
    GreaterThan,
    GreaterThanOrEquals,
    Contains,
    DoesNotContain,
    StartsWith,
    EndsWith,
    IsNull,
    IsNotNull,
    IsEmpty,
    IsNotEmpty,
    In,
    NotIn
}
