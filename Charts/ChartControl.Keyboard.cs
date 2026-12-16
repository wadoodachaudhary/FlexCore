// Marks: every mark is a Tab stop. Arrows: the chart is one stop and only Right and Left move between marks, since Blazor cannot stop the
// scroll of Up, Down, Home and End without JavaScript.
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Fx.ControlKit.Charts;

public partial class ChartControl
{
    /// <summary>Marks or Arrows is in effect on a type with marks.</summary>
    private bool _kbOn;

    /// <summary>Arrows is live: set by the first OnAfterRender, see <see cref="KbArrowsLive"/>.</summary>
    private bool _kbArrows;

    /// <summary>Arrows is wanted but not live yet. The marks are Tab stops until then.</summary>
    private bool _kbArrowsDue;

    private bool _kbArrowsDrawn;

    /// <summary>Index of the mark focused before Arrows was live, or -1. Its new element takes focus, see
    /// <see cref="KbHandOff"/>.</summary>
    private int _kbHandoff = -1;

    private readonly List<EventCallback<FocusEventArgs>> _kbEarlyFocusCallbacks = new();

    private EventCallback<FocusEventArgs> _kbEarlyBlur;

    /// <summary>One bit per width set (fx-dt-xs to fx-dt-w).</summary>
    private const int KbAllWidths = (1 << 7) - 1;

    /// <summary>Slot is null while hover is off: focus then opens no card.</summary>
    private sealed record KbStop(string Name, HoverSlot? Slot, int Widths = KbAllWidths);

    /// <summary>In draw order. Cleared at the start of each render and filled by MarkAttrs.</summary>
    private readonly List<KbStop> _kbStops = new();

    /// <summary>Kept between renders, so the handler ids stay the same.</summary>
    private readonly List<EventCallback<FocusEventArgs>> _kbFocusCallbacks = new();

    private EventCallback<FocusEventArgs> _kbBlur;
    private EventCallback<KeyboardEventArgs> _kbKey;

    /// <summary>The stop whose card is open, or -1.</summary>
    private int _kbIndex = -1;

    /// <summary>A focused stop with another name has new data, so its card opens again.</summary>
    private string? _kbShownName;

    /// <summary>The focused stop's card, also while a pointer card covers it.</summary>
    private TipState? _kbTip;

    /// <summary>Kept so the pointer's card can come back when a stop loses focus.</summary>
    private TipState? _pointerTip;

    private TooltipLayer? _dockLayer;

    private RenderFragment? _dockLayerFragment;

    /// <summary>Passed to a hover slot in place of a pointer event: it tells TipEnter to dock the card.</summary>
    private static readonly MouseEventArgs DockedArgs = new();

    // Arrows

    /// <summary>By stop index, captured with @key so an element keeps its index.</summary>
    private KbRefList? _kbRefList;
    private KbRefList KbRefs => _kbRefList ??= new KbRefList(this);

    /// <summary>A reference is captured when an element is inserted. One captured for the focused mark means its old element is gone, so
    /// focus goes to the stop.</summary>
    private sealed class KbRefList(ChartControl chart)
    {
        private readonly List<ElementReference> _items = new();
        public int Count => _items.Count;
        public void Reserve(int count) { while (_items.Count < count) _items.Add(default); }
        public ElementReference this[int index]
        {
            get => _items[index];
            set
            {
                _items[index] = value;
                if (index == chart._kbAt && chart._kbInside) chart._kbRefocus = true;
            }
        }
    }

    private ElementReference _kbRoot;

    /// <summary>Captured while the stop has focus means the stop is new, so it takes focus.</summary>
    private ElementReference KbRootRef
    {
        get => _kbRoot;
        set
        {
            _kbRoot = value;
            if (_kbInside && _kbOnRoot) _kbRefocus = true;
        }
    }

    private bool _kbRootWritten;

    /// <summary>The focused mark, or -1. It stays set when Escape closes the card, so the next arrow goes on from there.</summary>
    private int _kbAt = -1;

    private bool _kbOnRoot;

    private bool _kbInside;

    /// <summary>Moves the browser has not answered yet, and the last mark asked for. A key pressed meanwhile goes on from that
    /// mark.</summary>
    private int _kbMoving, _kbPending = -1;

    /// <summary>After this render the stop takes focus.</summary>
    private bool _kbRefocus;

    private EventCallback<FocusEventArgs> _kbRootFocus, _kbFocusIn, _kbFocusOut;
    private EventCallback<KeyboardEventArgs> _kbArrowKey;

    private bool KbDockOn => _kbOn && ShowTooltips && HoverWanted;

    private void KbParametersSet()
    {
        if (!_kbOn)
        {
            _kbIndex = -1;
            _kbTip = null;
            _kbShownName = null;
            _pointerTip = null;
        }
        if (!KbDockOn) _dockLayer = null;
        _kbArrowsDue = _kbOn && !_kbArrows && EffectiveKeyboard == ChartKeyboard.Arrows;
        if (!_kbArrows)
        {
            _kbAt = -1;
            _kbOnRoot = false;
            _kbInside = false;
            _kbRefocus = false;
            if (!_kbArrowsDue) _kbHandoff = -1;
        }
    }

    private string? KbCss(string? css) => !_kbOn ? css : string.IsNullOrEmpty(css) ? "fx-ks" : css + " fx-ks";

    /// <summary>Reads the next hover slot before the mark's Hover() takes it, so call this first. Arrows marks get focus handlers even with
    /// hover off, because the arrow keys need the focused mark.</summary>
    private void KbStopAttrs(Dictionary<string, object> attrs, string name)
    {
        int index = _kbStops.Count;
        var slot = PeekSlot();
        _kbStops.Add(new KbStop(name, slot));
        if (_kbArrows)
        {
            attrs["tabindex"] = "-1";
            KbRefs.Reserve(index + 1);
        }
        else if (_kbArrowsDue)
        {
            while (_kbEarlyFocusCallbacks.Count <= index)
            {
                int stop = _kbEarlyFocusCallbacks.Count;
                _kbEarlyFocusCallbacks.Add(new EventCallback<FocusEventArgs>(QuietReceiver.Instance, (Func<Task>)(() => Guarded(() => KbEarlyFocused(stop)))));
            }
            attrs["onfocus"] = _kbEarlyFocusCallbacks[index];
            attrs["onblur"] = _kbEarlyBlur.HasDelegate ? _kbEarlyBlur
                : _kbEarlyBlur = new EventCallback<FocusEventArgs>(QuietReceiver.Instance, (Func<Task>)(() => Guarded(KbEarlyBlur)));
            return;
        }
        else if (slot is null) return;
        while (_kbFocusCallbacks.Count <= index)
        {
            int stop = _kbFocusCallbacks.Count;
            _kbFocusCallbacks.Add(new EventCallback<FocusEventArgs>(QuietReceiver.Instance, (Func<Task>)(() => Guarded(() => KbFocused(stop)))));
        }
        attrs["onfocus"] = _kbFocusCallbacks[index];
        attrs["onblur"] = _kbBlur.HasDelegate ? _kbBlur
            : _kbBlur = new EventCallback<FocusEventArgs>(QuietReceiver.Instance, (Func<Task>)(() => Guarded(KbBlur)));
    }

    /// <summary>Read it before MarkAttrs, which adds the stop.</summary>
    private int KbNext => _kbStops.Count;

    /// <summary>Lets the arrow keys skip a dot group that the current width hides.</summary>
    private void KbWidths(int index, string sets)
    {
        if (!_kbArrows || sets.Length == 0 || index < 0 || index >= _kbStops.Count) return;
        int mask = 0;
        foreach (var css in sets.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int at = Array.IndexOf(KbWidthClasses, css);
            if (at >= 0) mask |= 1 << at;
        }
        if (mask != 0) _kbStops[index] = _kbStops[index] with { Widths = mask };
    }

    private static readonly string[] KbWidthClasses = { "fx-dt-xs", "fx-dt-t", "fx-dt-n", "fx-dt-s", "fx-dt-m", "fx-dt-l", "fx-dt-w" };

    private HoverSlot? PeekSlot()
    {
        if (!HoverWanted) return null;
        if (_hoverSlotCount == _hoverSlots.Count) _hoverSlots.Add(new HoverSlot(this));
        return _hoverSlots[_hoverSlotCount];
    }

    private EventCallback<KeyboardEventArgs> KbKeyDown => !_kbOn || _kbArrows ? default
        : _kbKey.HasDelegate ? _kbKey
        : _kbKey = new EventCallback<KeyboardEventArgs>(QuietReceiver.Instance, (Func<KeyboardEventArgs, Task>)(e => Guarded(() => KbKey(e))));

    /// <summary>Other keys keep their browser action.</summary>
    private Task KbKey(KeyboardEventArgs e) => e.Key == "Escape" ? KbCloseCards() : Task.CompletedTask;

    private async Task KbCloseCards()
    {
        bool told = _kbIndex >= 0 || _hovering;
        _kbIndex = -1;
        _kbTip = null;
        _kbShownName = null;
        _pointerTip = null;
        _hovering = false;
        _tipLeaving = false;
        _dockLayer?.Hide();
        _tipLayer?.Hide();
        if (told && PointHover.HasDelegate) await PointHover.InvokeAsync(null);
    }

    /// <summary>A mark without a hover slot opens no card but still counts as focused.</summary>
    private Task KbFocused(int index)
    {
        if (_kbArrows)
        {
            _kbAt = index;
            _kbOnRoot = false;
        }
        if (index < 0 || index >= _kbStops.Count || _kbStops[index].Slot?.Enter is null) return Task.CompletedTask;
        _kbIndex = index;
        return KbOpen(index);
    }

    private Task KbOpen(int index)
    {
        if (index < 0 || index >= _kbStops.Count || _kbStops[index].Slot?.Enter is not { } enter) return Task.CompletedTask;
        _kbShownName = _kbStops[index].Name;
        return enter(DockedArgs);
    }

    /// <summary>Places are percent of the dock. The card opens to the side with more room, and above for marks in the lower 40%.</summary>
    private async Task KbEnter(ChartTooltipContext ctx, double sx, double sy, double vbW, double vbH)
    {
        _kbTip = new TipState(ctx, sx / vbW * 100, sy / vbH * 100, sx > vbW * 0.5, sy > vbH * 0.6, Docked: true);
        if (ShowTooltips)
        {
            _tipLeaving = false;
            _tipLayer?.Hide();
            _dockLayer?.Show(_kbTip);
        }
        if (PointHover.HasDelegate) await PointHover.InvokeAsync(ctx);
    }

    private void KbPointerEnter(TipState state)
    {
        _pointerTip = state;
        _dockLayer?.Hide();
    }

    private void KbReshow()
    {
        if (_kbTip is { } tip && ShowTooltips && _dockLayer is { IsOpen: false } dock) dock.Show(tip);
    }

    /// <summary>While an arrow move is in flight, the blur of the old mark does nothing: the next mark opens its own card.</summary>
    private Task KbBlur()
    {
        if (_kbArrows)
        {
            if (_kbMoving > 0) return Task.CompletedTask;
            _kbAt = -1;
        }
        return KbCardClosed();
    }

    /// <summary>Leaves the arrow keys' place alone. Where the pointer is on a mark, its card comes back.</summary>
    private async Task KbCardClosed()
    {
        if (_kbIndex < 0) return;
        _kbIndex = -1;
        _kbTip = null;
        _kbShownName = null;
        _dockLayer?.Hide();
        var pointer = _hovering ? _pointerTip : null;
        if (pointer is not null && ShowTooltips) _tipLayer?.Show(pointer);
        if (PointHover.HasDelegate) await PointHover.InvokeAsync(pointer?.Tip);
    }

    /// <summary>Runs after each render, because removing the focused element sends no blur. It closes or refreshes the focused stop's card
    /// so that it follows the data.</summary>
    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        if (_kbHandoff >= 0) return _kbArrowsDrawn ? Guarded(KbHandOff) : Task.CompletedTask;
        if (_kbRefocus) return Guarded(KbRefocusRoot);
        if (_kbIndex < 0) return Task.CompletedTask;
        if (_kbIndex >= _kbStops.Count || _kbStops[_kbIndex].Slot?.Enter is null) return Guarded(KbCardClosed);
        return _kbStops[_kbIndex].Name != _kbShownName ? Guarded(() => KbOpen(_kbIndex)) : Task.CompletedTask;
    }

    private RenderFragment DockLayer => _dockLayerFragment ??= builder =>
    {
        builder.OpenComponent<TooltipLayer>(0);
        builder.AddComponentParameter(1, nameof(TooltipLayer.Card), _tipCardFragment ??= TipCard);
        builder.AddComponentReferenceCapture(2, layer => _dockLayer = (TooltipLayer)layer);
        builder.CloseComponent();
    };

    // Arrows: the stop and its keys

    /// <summary>Static and prerendered output never gets here and keeps every mark a stop. True when marks are drawn, so one more render
    /// must write the single stop.</summary>
    private bool KbArrowsLive()
    {
        if (_kbArrows || !_kbArrowsDue) return false;
        _kbArrows = true;
        return _kbStops.Count > 0;
    }

    /// <summary>The render that switches to Arrows replaces this element and the browser drops its focus, so the mark is noted for
    /// <see cref="KbHandOff"/>.</summary>
    private Task KbEarlyFocused(int index)
    {
        _kbHandoff = index;
        if (!_kbArrows) return KbFocused(index);
        return _kbArrowsDrawn ? KbHandOff() : Task.CompletedTask;
    }

    /// <summary>After the switch this blur may only mean a replaced element, so it does nothing.</summary>
    private Task KbEarlyBlur()
    {
        if (_kbArrows) return Task.CompletedTask;
        _kbHandoff = -1;
        return KbBlur();
    }

    /// <summary>Moves focus to the new element of the mark. Without one, or when focus does not land, the stop takes it.</summary>
    private async Task KbHandOff()
    {
        int index = _kbHandoff;
        _kbHandoff = -1;
        if (index < 0 || !_kbArrows) return;
        if (_kbRootWritten && index < _kbStops.Count && index < KbRefs.Count)
        {
            _kbAt = -1;
            _kbOnRoot = false;
            _kbMoving++;
            _kbPending = index;
            try { await KbFocus(KbRefs[index]); }
            finally { if (--_kbMoving == 0) _kbPending = -1; }
            if (_kbAt == index) return;
        }
        await KbBlur();
        if (_kbRootWritten && !_kbInside)
        {
            _kbOnRoot = true;
            await KbFocus(_kbRoot);
        }
    }

    private bool KbInStop(bool marks) => _kbArrows && marks;

    /// <summary>Whether the stop must take the drawing's height: a percentage or a var() resolves against the parent, which is the stop.
    /// The drawing then gets 100% (<see cref="KbBox"/>).</summary>
    private bool KbStopHeight(bool marks, string? box) => KbInStop(marks) && box is not null
        && box.StartsWith("height:", StringComparison.Ordinal) && !KbHeightOwn(box.AsSpan("height:".Length));

    /// <summary>Whether a CSS height is the same under any parent: plain lengths, the chart's own zoom, and calc, min, max and clamp of
    /// those.</summary>
    private static bool KbHeightOwn(ReadOnlySpan<char> value)
    {
        int i = 0, n = value.Length;
        while (i < n)
        {
            char c = value[i];
            if (char.IsWhiteSpace(c) || c is '+' or '-' or '*' or '/' or ',' or '(' or ')') { i++; continue; }
            if (char.IsAsciiDigit(c) || c == '.')
            {
                while (i < n && (char.IsAsciiDigit(value[i]) || value[i] == '.')) i++;
                if (i + 1 < n && value[i] is 'e' or 'E' && (char.IsAsciiDigit(value[i + 1])
                    || (value[i + 1] is '+' or '-' && i + 2 < n && char.IsAsciiDigit(value[i + 2]))))
                {
                    i += 2;
                    while (i < n && char.IsAsciiDigit(value[i])) i++;
                }
                int unit = i;
                while (i < n && char.IsAsciiLetter(value[i])) i++;
                if (i < n && value[i] == '%') return false;
                if (i > unit && !KbOwnUnits.Contains(value[unit..i].ToString().ToLowerInvariant())) return false;
                continue;
            }
            if (char.IsAsciiLetter(c))
            {
                int start = i;
                while (i < n && (char.IsAsciiLetter(value[i]) || value[i] == '-')) i++;
                var word = value[start..i].ToString().ToLowerInvariant();
                if (i < n && value[i] == '(')
                {
                    if (word is "calc" or "min" or "max" or "clamp") continue;
                    if (word != "var") return false;
                    int close = value[i..].IndexOf(')');
                    if (close < 0) return false;
                    var inner = value[(i + 1)..(i + close)].ToString().Split(',', 2);
                    if (inner[0].Trim() != "--fx-zoom" || (inner.Length == 2 && !double.TryParse(inner[1].Trim(),
                        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))) return false;
                    i += close + 1;
                    continue;
                }
                if (word is not ("auto" or "min-content" or "max-content" or "fit-content")) return false;
                continue;
            }
            return false;
        }
        return true;
    }

    private static readonly HashSet<string> KbOwnUnits = new(StringComparer.Ordinal)
    {
        "px", "cm", "mm", "q", "in", "pt", "pc",
        "em", "rem", "ex", "rex", "ch", "rch", "cap", "rcap", "ic", "ric", "lh", "rlh",
        "vw", "vh", "vi", "vb", "vmin", "vmax", "svw", "svh", "svi", "svb", "svmin", "svmax",
        "lvw", "lvh", "lvi", "lvb", "lvmin", "lvmax", "dvw", "dvh", "dvi", "dvb", "dvmin", "dvmax",
        "cqw", "cqh", "cqi", "cqb", "cqmin", "cqmax",
    };

    private string KbBox(bool marks, string box) => KbStopHeight(marks, box) ? "height:100%" : box;

    private string KbChartName => string.IsNullOrWhiteSpace(Title) ? EffectiveWords.Chart : Title;

    /// <summary>QuietReceiver: an event on these does not render the chart.</summary>
    private EventCallback<KeyboardEventArgs> KbArrowKeyDown => _kbArrowKey.HasDelegate ? _kbArrowKey
        : _kbArrowKey = new EventCallback<KeyboardEventArgs>(QuietReceiver.Instance, (Func<KeyboardEventArgs, Task>)(e => Guarded(() => KbArrowKey(e))));

    private EventCallback<FocusEventArgs> KbRootFocus => _kbRootFocus.HasDelegate ? _kbRootFocus
        : _kbRootFocus = new EventCallback<FocusEventArgs>(QuietReceiver.Instance, (Action)(() => { _kbOnRoot = true; _kbAt = -1; }));

    private EventCallback<FocusEventArgs> KbFocusIn => _kbFocusIn.HasDelegate ? _kbFocusIn
        : _kbFocusIn = new EventCallback<FocusEventArgs>(QuietReceiver.Instance, (Action)(() => _kbInside = true));

    private EventCallback<FocusEventArgs> KbFocusOut => _kbFocusOut.HasDelegate ? _kbFocusOut
        : _kbFocusOut = new EventCallback<FocusEventArgs>(QuietReceiver.Instance, (Action)(() => _kbInside = false));

    /// <summary>Keys bubble to the stop. Others keep their browser action, so the page still scrolls.</summary>
    private Task KbArrowKey(KeyboardEventArgs e)
    {
        if (e.AltKey || e.CtrlKey || e.MetaKey) return Task.CompletedTask;
        return e.Key switch
        {
            "ArrowRight" => KbStep(1),
            "ArrowLeft" => KbStep(-1),
            "Enter" or " " or "Spacebar" when _kbMoving == 0 && (_kbOnRoot || _kbAt < 0) => KbStep(1),
            "Escape" => KbEscape(),
            _ => Task.CompletedTask,
        };
    }

    /// <summary>Right is 1, Left is -1. Skips a mark hidden at this width: it tries each one and goes on when focus does not
    /// land.</summary>
    private async Task KbStep(int dir)
    {
        int n = _kbStops.Count;
        if (n == 0) return;
        int from = _kbMoving > 0 && _kbPending >= 0 ? _kbPending : _kbOnRoot || _kbAt < 0 || _kbAt >= n ? -1 : _kbAt;
        int widths = from >= 0 && from < n ? _kbStops[from].Widths : KbAllWidths;
        for (int i = from < 0 ? (dir > 0 ? 0 : n - 1) : from + dir; i >= 0 && i < n; i += dir)
        {
            int drawn = _kbStops[i].Widths;
            if ((drawn & widths) == 0) continue;
            bool shown = (widths & ~drawn) == 0;
            _kbMoving++;
            _kbPending = i;
            try { await KbFocus(KbRefs[i]); }
            finally { if (--_kbMoving == 0) _kbPending = -1; }
            if (shown || _kbAt == i) return;
            widths &= ~drawn;
        }
    }

    /// <summary>The first Escape closes the card, the next one goes back to the stop. Without a card one press does both.</summary>
    private async Task KbEscape()
    {
        bool told = _kbTip is not null || _hovering;
        bool shown = ShowTooltips && told;
        if (told) await KbCloseCards();
        if (shown) return;
        if (!_kbOnRoot && _kbAt >= 0 && _kbRootWritten) await KbFocus(_kbRoot);
    }

    private void KbRenderEnd()
    {
        _kbArrowsDrawn = _kbArrows;
        if (_kbArrows && _kbInside && _kbAt >= 0 && _kbAt >= _kbStops.Count) _kbRefocus = true;
    }

    private async Task KbRefocusRoot()
    {
        _kbRefocus = false;
        _kbAt = -1;
        await KbBlur();
        if (_kbRootWritten)
        {
            _kbOnRoot = true;
            await KbFocus(_kbRoot);
        }
    }

    /// <summary>A missing element or a closed circuit is no error here.</summary>
    private static async Task KbFocus(ElementReference element)
    {
        try { await element.FocusAsync(); }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or TaskCanceledException or InvalidOperationException) { }
    }
}
