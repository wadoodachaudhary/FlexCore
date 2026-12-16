using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Fx.ControlKit.Grid;

/// <summary>
/// Column width engine shared by <c>GridControl</c> and <c>TreeGridControl</c>: best fit
/// (size to content), fit to the grid (proportional scale to the available width), the
/// bounds and rounding both apply, the DOM measurement call, the estimate used when the
/// DOM cannot be measured, the grip double-click detection and the table width style.
/// The controls keep only what differs between them — how their columns, cell values,
/// widths and events are reached — and hand the numbers here.
/// </summary>
internal static class ColumnAutoFit
{
    public const double DefaultMinWidth = 40;
    public const double DefaultCeilingPx = 2000;
    public const int DefaultSampleSize = 50;
    /// <summary>Two grip mousedowns on the same column within this window are a double-click.</summary>
    public const int GripDoubleClickMs = 700;
    /// <summary>How far apart the server may see two presses the browser itself counted as a
    /// double-click.</summary>
    public const int GripBrowserDoubleClickMs = 2500;
    /// <summary>Width a column with no width at all is treated as while scaling.</summary>
    public const double FallbackWidthPx = 120;
    /// <summary>Most display texts per column sent to the browser for an every-row best fit.</summary>
    public const int TextCandidateLimit = 256;
    public const string JsMeasureFunction = "measureColumnContentWidths";
    public const string JsAvailableWidthFunction = "measureGridAvailableWidth";
    private const string ContainerWidthKey = "__fxContainerWidth";

    /// <summary>"123" / "123px" → 123; percentages and anything else → null (GridControl's
    /// own parse, unchanged, so a column's MinWidth/MaxWidth mean what they always did).</summary>
    public static double? TryParseWidthPx(string? width)
    {
        if (string.IsNullOrWhiteSpace(width))
            return null;
        var trimmed = width.Trim();
        if (trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^2];
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var px)
            ? px
            : null;
    }

    /// <summary>Character-count estimate of a column's content width, used when the DOM
    /// could not be measured (prerender, torn-down circuit, grid not laid out yet).</summary>
    public static double EstimateWidth(string? headerText, IEnumerable<string?>? sampleTexts, bool isNumeric)
    {
        var maxLen = headerText?.Length ?? 0;
        if (sampleTexts != null)
        {
            foreach (var text in sampleTexts)
            {
                if (string.IsNullOrEmpty(text))
                    continue;
                if (text.Length > maxLen)
                    maxLen = text.Length;
            }
        }

        var px = (maxLen * 7.6) + 36;
        if (isNumeric)
            px += 12;
        return Math.Clamp(px, 80, 520);
    }

    /// <summary>The estimate above for a header that shows icons beside its caption (GridControl's
    /// Modern theme): the caption is estimated on its own, plus <paramref name="headerAllowancePx"/>
    /// (the header's padding, borders and icon boxes), and the wider of that and the plain estimate
    /// wins. 0 or less gives the plain estimate unchanged.</summary>
    public static double EstimateWidth(string? headerText, IEnumerable<string?>? sampleTexts, bool isNumeric, double headerAllowancePx)
    {
        var px = EstimateWidth(headerText, sampleTexts, isNumeric);
        if (!(headerAllowancePx > 0))
            return px;
        var header = ((headerText?.Length ?? 0) * 7.6) + headerAllowancePx;
        return Math.Clamp(Math.Max(px, header), 80, 520);
    }

    /// <summary>A column's own MinWidth/MaxWidth beat the grid-wide defaults; px only,
    /// since a percentage cannot be compared against a measured pixel width.</summary>
    public static (double Min, double Max) ResolveBounds(string? minWidth, string? maxWidth, double gridMin, double gridMax, double ceilingPx)
    {
        var min = TryParseWidthPx(minWidth) ?? gridMin;
        var max = TryParseWidthPx(maxWidth) ?? (gridMax > 0 ? gridMax : ceilingPx);
        if (max < min) max = min;
        return (min, max);
    }

    /// <summary>The longest distinct display texts of a column, longest first, at most
    /// <paramref name="limit"/>. The browser ranks them by their rendered width, so a text with
    /// wide letters is not lost to a longer one of narrow letters within the limit.</summary>
    public static string[] LongestTexts(IEnumerable<string?> texts, int limit = TextCandidateLimit)
        => texts.Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(text => text.Length)
            .Take(Math.Max(1, limit))
            .ToArray();

    /// <summary>Asks grid-control.js for the intrinsic content width of each field. Returns
    /// null when the DOM is unavailable; the caller then falls back to
    /// <see cref="EstimateWidth(string, IEnumerable{string}, bool, double)"/>. The scroller's client width, when known, is reported
    /// through <paramref name="onContainerWidth"/> — the ceiling for unbounded columns — when it is over 80 px,
    /// and through <paramref name="onContainerReported"/> whatever it is: none is reported for a grid that is
    /// not laid out (display:none).
    /// <paramref name="texts"/> (field → display texts) adds rows the DOM does not hold: the
    /// browser measures them in the font of that column's rendered cells.</summary>
    public static async Task<Dictionary<string, double>?> MeasureAsync(
        IJSObjectReference? module, ElementReference host, IReadOnlyList<string> fields,
        int sampleSize, ColumnAutoFitDomOptions dom, Action<double>? onContainerWidth,
        IReadOnlyDictionary<string, string[]>? texts = null, Action<double>? onContainerReported = null)
    {
        if (module == null || fields.Count == 0)
            return null;
        try
        {
            var measured = await module.InvokeAsync<Dictionary<string, double>?>(
                JsMeasureFunction, host, fields, Math.Max(1, sampleSize), dom.ToJs(), texts);
            if (measured != null && measured.TryGetValue(ContainerWidthKey, out var containerPx))
            {
                measured.Remove(ContainerWidthKey);
                // Any width at all means the grid is laid out; the ceiling only takes a usable one.
                onContainerReported?.Invoke(containerPx);
                if (containerPx > 80)
                    onContainerWidth?.Invoke(containerPx);
            }
            return measured;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The width the DATA columns can share: the scroll surface minus its non-data
    /// header cells (checkbox / selector / reorder) and the table's border overhead, all as
    /// rendered; 0 when the DOM is unavailable.</summary>
    /// <param name="gridWidthPx">When given, the width the data columns could share were the grid this wide
    /// (borders, scrollbar and the non-data cells taken off as rendered) instead of as wide as it is.</param>
    public static async Task<double> MeasureAvailableWidthAsync(IJSObjectReference? module, ElementReference host, ColumnAutoFitDomOptions dom,
        double? gridWidthPx = null)
    {
        if (module == null)
            return 0;
        try
        {
            return gridWidthPx is double width
                ? await module.InvokeAsync<double>(JsAvailableWidthFunction, host, dom.Scroller, dom.FieldAttribute, width)
                : await module.InvokeAsync<double>(JsAvailableWidthFunction, host, dom.Scroller, dom.FieldAttribute);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>Best fit: each target sized to its measured (or estimated) content, clamped
    /// to its bounds and rounded. Only columns whose width actually changes are returned.</summary>
    public static List<ColumnWidthChange> ComputeBestFit(
        IReadOnlyList<ColumnAutoFitTarget> targets, IReadOnlyDictionary<string, double>? measured,
        double gridMin, double gridMax, double ceilingPx, double widthScale = 1)
    {
        var changes = new List<ColumnWidthChange>();
        var scale = double.IsFinite(widthScale) && widthScale >= 1 ? widthScale : 1;
        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            var content = measured != null
                          && target.Field.Length > 0
                          && measured.TryGetValue(target.Field, out var px)
                          && px > 0
                ? px
                : EstimateWidth(target.HeaderText, target.SampleTexts?.Invoke(), target.IsNumeric, target.HeaderAllowancePx);

            var (min, max) = ResolveBounds(target.MinWidth, target.MaxWidth, gridMin, gridMax, ceilingPx);
            var width = Math.Round(Math.Clamp(content * scale, min, max));
            if (Math.Abs(target.CurrentWidth - width) < 0.5)
                continue;
            changes.Add(new ColumnWidthChange(i, target.Field, target.CurrentWidth, width));
        }
        return changes;
    }

    /// <summary>Fit to grid: every target GROWS proportionally so together they exactly fill
    /// <paramref name="available"/> — unlike best fit, which sizes each column to its content.
    /// Columns that already reach or overflow the pane are left alone (owner 2026-09-21: the
    /// command fills free space; it never crushes a wide layout down to the pane and its
    /// scrollbar). The last column takes the rounding remainder; each column is floored at
    /// its minimum.</summary>
    public static List<ColumnWidthChange> ComputeFitToWidth(
        IReadOnlyList<ColumnAutoFitTarget> targets, double available,
        double gridMin, double gridMax, double ceilingPx)
    {
        var changes = new List<ColumnWidthChange>();
        if (targets.Count == 0 || available <= targets.Count * 20)
            return changes;

        var current = targets.Sum(t => t.CurrentWidth > 0 ? t.CurrentWidth : FallbackWidthPx);
        if (current <= 0 || current >= available)
            return changes;

        var factor = available / current;
        var assigned = 0d;
        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            var basis = target.CurrentWidth > 0 ? target.CurrentWidth : FallbackWidthPx;
            var width = i == targets.Count - 1
                ? Math.Round(available - assigned)
                : Math.Round(basis * factor);
            var (min, _) = ResolveBounds(target.MinWidth, target.MaxWidth, gridMin, gridMax, ceilingPx);
            width = Math.Max(width, min);
            assigned += width;
            if (Math.Abs(target.CurrentWidth - width) >= 0.5)
                changes.Add(new ColumnWidthChange(i, target.Field, target.CurrentWidth, width));
        }
        return changes;
    }

    /// <summary>Scale to a width: the columns keep their proportions and together take exactly
    /// <paramref name="available"/>, growing or shrinking (a pane resized by the user's drag). A column
    /// that does not take part in a fit (AllowAutoFit false: a tick box, an icon column) keeps its
    /// width. Each scaled column stays within its bounds; the last scaled one takes the rounding
    /// remainder. When the scaled columns cannot fit at their minimums they stay at them and the
    /// grid scrolls.</summary>
    /// <param name="basisWidths">The widths whose proportions are kept, one per target (the widths the
    /// columns had before an earlier scale bent them at a bound); null keeps the present ones.</param>
    public static List<ColumnWidthChange> ComputeScaleToWidth(
        IReadOnlyList<ColumnAutoFitTarget> targets, double available,
        double gridMin, double gridMax, double ceilingPx, IReadOnlyList<double>? basisWidths = null)
    {
        var changes = new List<ColumnWidthChange>();
        if (targets.Count == 0 || !double.IsFinite(available) || available <= 0)
            return changes;

        double Basis(int i)
        {
            var width = basisWidths != null && i < basisWidths.Count && basisWidths[i] > 0 ? basisWidths[i] : targets[i].CurrentWidth;
            return width > 0 ? width : FallbackWidthPx;
        }

        var pinned = 0d;
        var scaled = new List<int>(targets.Count);
        for (var i = 0; i < targets.Count; i++)
        {
            if (targets[i].AllowAutoFit) scaled.Add(i);
            else pinned += targets[i].CurrentWidth > 0 ? targets[i].CurrentWidth : FallbackWidthPx;
        }
        if (scaled.Count == 0)
            return changes;

        // Share the room in proportion; a column its share would take past a bound is held at the bound and the
        // rest share what is left, again in proportion, until every share is within its column's bounds.
        var widths = new Dictionary<int, double>();
        var free = new List<int>(scaled);
        var room = Math.Max(0, available - pinned);
        while (free.Count > 0)
        {
            var total = free.Sum(Basis);
            var factor = total > 0 ? room / total : 0;
            var held = new List<int>();
            foreach (var i in free)
            {
                var (min, max) = ResolveBounds(targets[i].MinWidth, targets[i].MaxWidth, gridMin, gridMax, ceilingPx);
                var share = Basis(i) * factor;
                if (share < min) { widths[i] = min; held.Add(i); }
                else if (share > max) { widths[i] = max; held.Add(i); }
            }
            if (held.Count == 0)
            {
                // Whole pixels: the last free column takes the rounding remainder.
                var assigned = 0d;
                for (var k = 0; k < free.Count; k++)
                {
                    var i = free[k];
                    var width = k == free.Count - 1 ? Math.Round(room - assigned) : Math.Round(Basis(i) * factor);
                    var (min, max) = ResolveBounds(targets[i].MinWidth, targets[i].MaxWidth, gridMin, gridMax, ceilingPx);
                    widths[i] = Math.Clamp(width, min, Math.Max(min, max));
                    assigned += widths[i];
                }
                break;
            }
            foreach (var i in held)
            {
                room = Math.Max(0, room - widths[i]);
                free.Remove(i);
            }
        }

        foreach (var i in scaled)
        {
            if (Math.Abs(targets[i].CurrentWidth - widths[i]) >= 0.5)
                changes.Add(new ColumnWidthChange(i, targets[i].Field, targets[i].CurrentWidth, widths[i]));
        }
        return changes;
    }

    /// <summary>Page Width: combines content best fit with bounded proportional scaling
    /// (increasing when best-fit columns leave spare room, decreasing when they exceed the
    /// container) so all visible columns fit <paramref name="available"/>.</summary>
    public static List<ColumnWidthChange> ComputePageWidth(
        IReadOnlyList<ColumnAutoFitTarget> targets, IReadOnlyDictionary<string, double>? measured,
        double available, double gridMin, double gridMax, double ceilingPx, double widthScale = 1)
    {
        var changes = new List<ColumnWidthChange>();
        if (targets.Count == 0 || available <= 0)
            return changes;

        var pinnedWidth = 0d;
        var scalableIndices = new List<int>(targets.Count);
        for (var i = 0; i < targets.Count; i++)
        {
            if (targets[i].AllowAutoFit)
            {
                scalableIndices.Add(i);
            }
            else
            {
                var cur = targets[i].CurrentWidth;
                pinnedWidth += cur > 0 ? cur : FallbackWidthPx;
            }
        }

        var count = scalableIndices.Count;
        if (count == 0)
            return changes;

        var targetTotal = Math.Max(0d, Math.Round(available - pinnedWidth));
        var scale = double.IsFinite(widthScale) && widthScale >= 1 ? widthScale : 1;
        var basis = new double[count];
        var mins = new double[count];
        var maxs = new double[count];

        for (var k = 0; k < count; k++)
        {
            var target = targets[scalableIndices[k]];
            var content = measured != null
                          && target.Field.Length > 0
                          && measured.TryGetValue(target.Field, out var px)
                          && px > 0
                ? px
                : EstimateWidth(target.HeaderText, target.SampleTexts?.Invoke(), target.IsNumeric, target.HeaderAllowancePx);

            var (rawMin, basisMax) = ResolveBounds(target.MinWidth, target.MaxWidth, gridMin, gridMax, ceilingPx);
            var min = Math.Max(1d, Math.Round(rawMin));
            var explicitMax = TryParseWidthPx(target.MaxWidth) ?? (gridMax > 0 ? gridMax : (double?)null);
            var max = explicitMax.HasValue
                ? Math.Max(min, Math.Round(explicitMax.Value))
                : Math.Max(min, Math.Round(Math.Max(basisMax, targetTotal)));

            mins[k] = min;
            maxs[k] = max;
            basis[k] = Math.Clamp(content * scale, min, Math.Max(min, basisMax));
        }

        var widths = new double[count];
        var sumMin = mins.Sum();
        var sumMax = maxs.Sum();
        if (targetTotal <= sumMin)
        {
            Array.Copy(mins, widths, count);
        }
        else if (targetTotal >= sumMax)
        {
            Array.Copy(maxs, widths, count);
        }
        else
        {
            var locked = new bool[count];
            var remaining = targetTotal;
            while (true)
            {
                var freeBasis = 0d;
                var freeCount = 0;
                for (var k = 0; k < count; k++)
                {
                    if (locked[k]) continue;
                    freeBasis += basis[k];
                    freeCount++;
                }
                if (freeCount == 0)
                    break;

                var factor = freeBasis > 0 ? remaining / freeBasis : 1d;
                var clamped = false;
                for (var k = 0; k < count; k++)
                {
                    if (locked[k]) continue;
                    var raw = freeBasis > 0 ? basis[k] * factor : remaining / freeCount;
                    if (raw < mins[k] - 1e-6)
                    {
                        widths[k] = mins[k];
                        locked[k] = true;
                        remaining -= mins[k];
                        clamped = true;
                    }
                    else if (raw > maxs[k] + 1e-6)
                    {
                        widths[k] = maxs[k];
                        locked[k] = true;
                        remaining -= maxs[k];
                        clamped = true;
                    }
                }

                if (!clamped)
                {
                    var lastFree = -1;
                    for (var k = 0; k < count; k++)
                        if (!locked[k]) lastFree = k;

                    var assigned = 0d;
                    for (var k = 0; k < count; k++)
                    {
                        if (locked[k]) continue;
                        if (k == lastFree)
                        {
                            widths[k] = Math.Clamp(Math.Round(remaining - assigned), mins[k], maxs[k]);
                        }
                        else
                        {
                            var w = Math.Clamp(
                                Math.Round(freeBasis > 0 ? basis[k] * factor : remaining / freeCount),
                                mins[k], maxs[k]);
                            widths[k] = w;
                            assigned += w;
                        }
                    }
                    break;
                }
            }
        }

        for (var k = 0; k < count; k++)
        {
            var idx = scalableIndices[k];
            var target = targets[idx];
            var width = widths[k];
            if (Math.Abs(target.CurrentWidth - width) >= 0.5)
                changes.Add(new ColumnWidthChange(idx, target.Field, target.CurrentWidth, width));
        }
        return changes;
    }

    /// <summary>Inline style of the table for a width mode. FitColumns keeps every column at
    /// its own width, so the table may end short of the container (slack after the last
    /// column) or run past it (horizontal scrollbar); FillAvailable stretches to the container
    /// and only overflows when the columns need more.</summary>
    public static string TableStyle(GridWidthMode mode, double totalWidthPx)
    {
        if (totalWidthPx <= 0)
            return mode == GridWidthMode.FitColumns ? "width:auto;min-width:0;" : "width:100%;";

        var widthPx = totalWidthPx.ToString("0.##", CultureInfo.InvariantCulture);
        return mode == GridWidthMode.FitColumns
            ? $"width:{widthPx}px;min-width:{widthPx}px;max-width:none;"
            : $"width:100%;min-width:{widthPx}px;max-width:none;";
    }
}

/// <summary>One column handed to <see cref="ColumnAutoFit"/>: identity, current width,
/// per-column bounds, and the sampled cell texts to estimate from when the DOM cannot be
/// measured (read lazily, so a successful measurement never formats a value).</summary>
internal sealed class ColumnAutoFitTarget
{
    public required string Field { get; init; }
    public string? HeaderText { get; init; }
    /// <summary>Current width in px; 0 when the column has none yet.</summary>
    public double CurrentWidth { get; init; }
    public string? MinWidth { get; init; }
    public string? MaxWidth { get; init; }
    public bool AllowAutoFit { get; init; } = true;
    public bool IsNumeric { get; init; }
    public Func<IEnumerable<string?>>? SampleTexts { get; init; }
    /// <summary>Header padding, borders and icon boxes beside the caption, for the estimate;
    /// 0 (the default) keeps the plain estimate.</summary>
    public double HeaderAllowancePx { get; init; }
}

/// <summary>A width the engine wants applied; <see cref="Index"/> is the column's position
/// in the targets list the engine was given.</summary>
internal readonly record struct ColumnWidthChange(int Index, string Field, double OldWidth, double NewWidth);

/// <summary>Where grid-control.js finds a control's header cells, header labels, data cells
/// and scroll surface — the only thing the measurement differs by between the two grids.</summary>
internal sealed record ColumnAutoFitDomOptions(
    string FieldAttribute, string HeaderText, string Scroller, string HeaderIcons,
    double? HeaderSlack, double? IconWidth)
{
    /// <summary>GridControl: its original fixed allowances (18px round the caption, 16px per icon).</summary>
    public static readonly ColumnAutoFitDomOptions Grid = new(
        "data-field", ".fx-header-text", ".fx-grid-content",
        ".fx-sort-icon, .fx-filter-icon, .fx-filter-applied-mark",
        HeaderSlack: 18, IconWidth: 16);

    /// <summary>GridControl under the Modern theme: its header padding and font differ from the
    /// default look and its icons have fixed boxes, so (as for TreeGridControl) the header cell's
    /// own edges and each icon's real box with its margins are measured, and the sort index, the
    /// filter clear badge and the column menu button count as icons too.</summary>
    public static readonly ColumnAutoFitDomOptions GridModern = Grid with
    {
        HeaderIcons = ".fx-sort-icon, .fx-sort-index, .fx-filter-clear, .fx-filter-icon, .fx-filter-applied-mark, .fx-column-menu-button",
        HeaderSlack = null,
        IconWidth = null,
    };

    /// <summary>TreeGridControl: header padding differs between compact and default, so the
    /// header cell's own edges and each icon's real width are measured.</summary>
    public static readonly ColumnAutoFitDomOptions TreeGrid = new(
        "data-tree-field", ".fx-treegrid-header-text", ".fx-treegrid-content",
        ".fx-treegrid-sort-glyph, .fx-treegrid-filter-button, .fx-treegrid-header-icon-button",
        HeaderSlack: null, IconWidth: null);

    public object ToJs() => new
    {
        fieldAttribute = FieldAttribute, headerText = HeaderText, scroller = Scroller,
        headerIcons = HeaderIcons, headerSlack = HeaderSlack, iconWidth = IconWidth
    };
}

/// <summary>
/// Double-click on a column's resize grip, detected from two mousedowns rather than the DOM's
/// dblclick event: a real hand jitters a pixel or two, which resizes the column, which fires
/// the layout event, which makes hosts that re-key their columns rebuild the header — and a
/// browser only fires dblclick when both clicks land on the SAME element, so the rebuilt grip
/// never sees one. mousedown always arrives before the rebuild, so this survives it.
/// </summary>
internal sealed class GripDoubleClickDetector
{
    private string? _field;
    private DateTime _at;

    /// <summary>Records a grip mousedown; true when it completes a double-click on
    /// <paramref name="field"/> (a third click then starts a fresh pair).
    /// <paramref name="clickCount"/> is the browser's own count for the press
    /// (<c>MouseEventArgs.Detail</c>): the server times the presses only after the network
    /// has carried them, and jitter on a slow link can stretch a real double-click past
    /// <paramref name="windowMs"/>.</summary>
    public bool Register(string? field, DateTime now, long clickCount = 0, int windowMs = ColumnAutoFit.GripDoubleClickMs)
    {
        var elapsedMs = (now - _at).TotalMilliseconds;
        var isDoubleClick = _field != null
            && string.Equals(_field, field, StringComparison.Ordinal)
            && (elapsedMs <= windowMs
                || clickCount >= 2 && elapsedMs <= ColumnAutoFit.GripBrowserDoubleClickMs);
        _field = field;
        _at = now;
        if (isDoubleClick)
            _field = null;
        return isDoubleClick;
    }

    /// <summary>A deliberate drag is not half of a double-click.</summary>
    public void Reset() => _field = null;
}
