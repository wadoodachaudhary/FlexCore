using System.Globalization;
using Fx.ControlKit.Grid;

namespace Fx.ControlKit.Charts;

// Chooses the captions that fit, never the data points.
internal static class ChartAxisLabelLayout
{
    internal static double MeasureWidth(string caption, double fontSize, bool bold = false, bool italic = false)
    {
        try { return NativePdfPage.MeasureText(caption, fontSize, "Arial", bold, italic); }
        catch (NotSupportedException)
        {
            // One em per UTF-16 unit, for scripts outside the PDF fonts.
            return caption.Length * fontSize;
        }
    }

    /// <summary>For the view box, reports and print. Screen rows use <see cref="Place"/>.</summary>
    internal static HashSet<int> Select(IReadOnlyList<string> labels, Func<int, double> position,
        double fontSize, double angle = 0, string anchor = "middle", bool bold = false,
        bool italic = false, ChartAxis? axis = null, int maximumCount = int.MaxValue,
        double minimumX = double.NegativeInfinity, double maximumX = double.PositiveInfinity,
        double maximumDepth = double.PositiveInfinity)
    {
        if (labels.Count == 0) return [];
        if (axis?.AutoSkipLabels == false) return Enumerable.Range(0, labels.Count).ToHashSet();
        var limit = Math.Max(1, Math.Min(maximumCount, axis?.TickCount ?? int.MaxValue));
        var gap = axis?.MinimumLabelGap ?? 4;
        if (!double.IsFinite(gap) || gap < 0) gap = 4;
        var radians = angle * Math.PI / 180;
        var cosine = Math.Cos(radians);
        var sine = Math.Sin(radians);
        var bounds = labels.Select((caption, index) =>
        {
            var width = MeasureWidth(caption, fontSize, bold, italic);
            var offset = anchor == "end" ? -width : anchor == "middle" ? -width / 2 : 0;
            var corners = new[] { (offset, -fontSize), (offset + width, -fontSize),
                (offset, fontSize * .3), (offset + width, fontSize * .3) };
            var horizontal = corners.Select(corner => corner.Item1 * cosine - corner.Item2 * sine).ToArray();
            var depth = corners.Max(corner => corner.Item1 * sine + corner.Item2 * cosine);
            return (Left: position(index) + horizontal.Min(), Right: position(index) + horizontal.Max(), Depth: depth);
        }).ToArray();
        var eligible = bounds.Select(bound => bound.Left >= minimumX && bound.Right <= maximumX
            && bound.Depth <= maximumDepth).ToArray();
        if (!eligible.Any(value => value)) return [];
        bool Fits(IEnumerable<int> indices)
        {
            var ordered = indices.Select(index => bounds[index]).OrderBy(bound => bound.Left).ToArray();
            return ordered.Zip(ordered.Skip(1)).All(pair => pair.First.Right + gap <= pair.Second.Left);
        }
        for (var stride = Math.Max(1, (int)Math.Ceiling((double)labels.Count / limit)); stride <= labels.Count; stride++)
        {
            var selected = Enumerable.Range(0, (labels.Count - 1) / stride + 1)
                .Select(index => index * stride).Where(index => eligible[index]).ToHashSet();
            if (selected.Count == 0 || !Fits(selected)) continue;
            var last = labels.Count - 1;
            if (eligible[last] && selected.Count < limit && !selected.Contains(last) && Fits(selected.Append(last))) selected.Add(last);
            return selected;
        }
        return [Array.FindIndex(eligible, value => value)];
    }

    // Caption rows on screen

    /// <summary>A row measured once, then laid out by <see cref="Place"/> for each plot width.</summary>
    internal sealed class CaptionRow
    {
        /// <summary>An empty caption is never shown.</summary>
        internal required string[] Captions { get; init; }
        /// <summary>In px: <see cref="ScreenWidth"/>, or <see cref="MeasureWidth"/> on a row that TickCount caps.</summary>
        internal required double[] Widths { get; init; }
        /// <summary>Each caption's place in a count of equal steps, null on any other row.</summary>
        internal long[]? Counts { get; init; }
        /// <summary>Multiples of the step to try, smallest first.</summary>
        internal long[] Multipliers { get; init; } = [];
        /// <summary>Shown wherever they fit, most important first. Captions they overlap are dropped.</summary>
        internal int[] Kept { get; init; } = [];
        /// <summary>Shown only where they drop no other caption.</summary>
        internal int[] Wanted { get; init; } = [];
        /// <summary>Every caption, even where they overlap (AutoSkipLabels false).</summary>
        internal bool ShowAll { get; init; }
        internal int Limit { get; init; } = int.MaxValue;
        /// <summary>In px.</summary>
        internal double Gap { get; init; } = 4;
        /// <summary>Also try the strides that land on both the first and the last caption.</summary>
        internal bool EdgeStrides { get; init; }
        /// <summary>Take only steps whose captions fit as they stand, so the labels stay evenly spaced.</summary>
        internal bool EvenSteps { get; init; }
        /// <summary>Strides count only the captions that are not empty.</summary>
        internal bool SparseStrides { get; init; }
        /// <summary>Show a wanted caption only where it lies on the chosen step.</summary>
        internal bool WantedOnStep { get; init; }
        /// <summary>A step whose kept caption drops a neighbor must show two captions more to win.</summary>
        internal bool PreferEven { get; init; }
        /// <summary>Lay out at each width set's narrowest width only.</summary>
        internal bool SetWidthsOnly { get; init; }
        /// <summary>Widest word in px, for captions on two lines. Infinite where they may not wrap, null on a row that never
        /// does.</summary>
        internal Lazy<double>? WrapWidth { get; init; }
    }

    /// <summary>Space between captions on two lines, in px.</summary>
    internal const int WrapGap = 6;

    /// <summary>Least gap in px at 11 px type: about one character, so that two captions do not read as one name.</summary>
    internal const double ReadableGap = 6;

    /// <summary>The gap where every caption is a number, as two numbers do not read as one name.</summary>
    internal const double NumberGap = 5;

    static bool AllNumbers(IEnumerable<string> captions) => captions.All(text => !text.Any(c => char.IsLetter(c) || char.IsWhiteSpace(c)));

    /// <summary>Allowance over Arial for a character that neither width table holds.</summary>
    internal const double ScreenWidthScale = 1.1;

    /// <summary>Widths of U+0020 to U+007E in San Francisco at 8.8 px (--fx-zoom 0.8), in thousandths of an em, rounded up. The font runs
    /// narrower per em as it grows, so these bound larger type too.</summary>
    private static readonly short[] SanFranciscoEm =
    {
        301, 331, 498, 650, 650, 945, 731, 317, 402, 402, 492, 650, 317, 492, 317, 325, 650, 484, 624, 647, 664, 638, 657, 589,
        659, 657, 317, 317, 650, 650, 650, 533, 938, 694, 677, 736, 747, 616, 592, 767, 762, 288, 558, 679, 588, 894, 762, 792,
        655, 792, 673, 657, 654, 757, 694, 988, 699, 675, 682, 402, 325, 402, 650, 604, 520, 572, 634, 580, 634, 591, 382, 629,
        608, 267, 267, 563, 273, 890, 604, 611, 630, 629, 401, 543, 383, 604, 562, 794, 544, 563, 559, 402, 279, 402, 650,
    };

    /// <summary>The same characters in Segoe UI, for Windows.</summary>
    private static readonly short[] SegoeUiEm =
    {
        274, 285, 393, 591, 540, 819, 801, 230, 302, 302, 417, 685, 217, 400, 217, 390, 540, 540, 540, 540, 540, 540, 540, 540,
        540, 540, 217, 217, 685, 685, 685, 449, 956, 646, 574, 620, 702, 506, 489, 687, 710, 267, 357, 581, 471, 898, 749, 754,
        561, 754, 599, 532, 524, 688, 622, 935, 590, 553, 571, 302, 379, 302, 685, 416, 269, 509, 588, 462, 589, 523, 313, 589,
        566, 243, 243, 498, 243, 862, 566, 586, 588, 589, 348, 425, 339, 566, 480, 723, 459, 484, 453, 302, 240, 302, 685,
    };

    /// <summary>Kerning in thousandths of an em: 0 to 9 for a digit before a comma or period, 10 to 19 for a digit after one.</summary>
    private static readonly short[] SanFranciscoPointKerning =
    {
        -39, -25, -15, -34, -34, -34, -34, -107, -34, -39,
        -39, -29, -20, -29, -30, -32, -39, -34, -34, -39,
    };

    /// <summary>Pairs that San Francisco moves apart, in thousandths of an em.</summary>
    private static int SanFranciscoApart(char before, char after) =>
        (before, after) switch { ('7', '7') => 20, ('c', 't') => 10, ('ł', 'C' or 'G' or 'O' or 'Q') => 10, _ => 0 };

    /// <summary>Signs that number formats write, with their widths in San Francisco and Segoe UI in thousandths of an em. Null for any
    /// other character.</summary>
    private static (short SanFrancisco, short SegoeUi)? SymbolEm(char c) => c switch
    {
        '°' => (492, 377),
        '¢' => (650, 540),
        '£' => (650, 540),
        '¥' => (650, 540),
        '€' => (650, 540),
        '₹' => (650, 540),
        '￥' => (1023, 1000), // fullwidth yen sign, which a fallback font draws
        '¤' => (650, 556),
        '−' => (650, 685),   // minus sign U+2212
        '‰' => (1321, 1210),
        '∞' => (924, 817),
        'ł' => (339, 274),
        '\u00A0' => (301, 274), // no-break space
        '\u202F' => (161, 137), // narrow no-break space
        _ => null,
    };

    /// <summary>The wider of San Francisco and Segoe UI, so a gap holds on macOS and Windows at any --fx-zoom from 0.8 to 2.</summary>
    internal static double ScreenWidth(string caption, double fontSize)
    {
        double sanFrancisco = 0, segoe = 0, pointKerning = 0;
        System.Text.StringBuilder? other = null;
        char before = '\0';
        foreach (var c in caption)
        {
            if (c >= ' ' && c <= '~')
            {
                sanFrancisco += SanFranciscoEm[c - ' '];
                segoe += SegoeUiEm[c - ' '];
                // Pairs that San Francisco kerns
                if (char.IsAsciiDigit(before) && c is ',' or '.') pointKerning += SanFranciscoPointKerning[before - '0'];
                else if (before is ',' or '.' && char.IsAsciiDigit(c)) pointKerning += SanFranciscoPointKerning[10 + c - '0'];
                else sanFrancisco += SanFranciscoApart(before, c);
            }
            else if (SymbolEm(c) is { } symbol)
            {
                sanFrancisco += symbol.SanFrancisco;
                segoe += symbol.SegoeUi;
            }
            else (other ??= new()).Append(c);
            before = c;
        }
        // A character outside the tables may be wider than taken, so the kerning stays as a reserve.
        if (other is null) sanFrancisco += pointKerning;
        return Math.Max(sanFrancisco, segoe) * fontSize / 1000 + (other is null ? 0 : ScreenWidthScale * MeasureWidth(other.ToString(), fontSize));
    }

    /// <summary>Start and End are moved in from an end of the row. Wrap is centered on up to two lines.</summary>
    internal enum CaptionAnchor { Center, Start, End, Wrap }

    /// <summary>The first caption is kept, the last one only with <paramref name="keepLast"/> or where TickCount caps the row. Whole
    /// numbers in equal steps thin to round steps, other captions by stride.</summary>
    internal static CaptionRow CategoryRow(IReadOnlyList<string?> captions, double fontSize, ChartAxis? axis, bool sparse = false, bool keepLast = false, bool wrap = false)
    {
        var texts = captions.Select(caption => caption ?? "").ToArray();
        var gap = axis?.MinimumLabelGap ?? 4;
        if (!double.IsFinite(gap) || gap < 0) gap = 4;
        int first = Array.FindIndex(texts, text => text.Length > 0), last = Array.FindLastIndex(texts, text => text.Length > 0);
        var counts = WholeNumberCounts(texts);
        var limit = Math.Max(1, axis?.TickCount ?? int.MaxValue);
        bool capped = limit < texts.Count(text => text.Length > 0);
        bool kept2 = keepLast && !capped && last != first;
        return new CaptionRow
        {
            Captions = texts,
            Widths = texts.Select(text => text.Length == 0 ? 0 : capped ? MeasureWidth(text, fontSize) : ScreenWidth(text, fontSize)).ToArray(),
            Counts = counts,
            Multipliers = counts is null ? [] : RoundMultipliers(1, Math.Abs(counts[last] - counts[first]), [1, 2, 2.5, 5]),
            Kept = first < 0 ? [] : capped || kept2 ? new[] { first, last }.Distinct().ToArray() : [first],
            Wanted = first < 0 || last == first || capped || kept2 ? [] : [last],
            WantedOnStep = !capped,
            EdgeStrides = !capped || counts is not null,
            ShowAll = axis?.AutoSkipLabels == false,
            Limit = limit,
            Gap = capped ? gap : Math.Max(gap, (AllNumbers(texts) ? NumberGap : ReadableGap) * fontSize / 11),
            SparseStrides = sparse,
            PreferEven = !capped,
            SetWidthsOnly = capped,
            WrapWidth = !wrap || capped ? null : new(() => !Array.Exists(texts, text => text.Contains(' ')) || IsSequence(texts) ? double.PositiveInfinity
                : texts.SelectMany(text => text.Split(' ')).Max(word => word.Length == 0 ? 0 : ScreenWidth(word, fontSize))),
        };
    }

    /// <summary>True for dates, and for the same letters with other numbers (Week 12, Room 104), where a reader can fill in one left
    /// out.</summary>
    private static bool IsSequence(string[] texts)
    {
        var captions = Array.FindAll(texts, text => text.Length > 0);
        if (!Array.TrueForAll(captions, text => text.Any(char.IsDigit))) return false;
        if (captions.Select(text => string.Concat(text.Where(char.IsLetter))).Distinct().Count() <= 1) return true;
        return Array.TrueForAll(captions, text => DateTime.TryParse(text, CultureInfo.CurrentCulture, out _) || DateTime.TryParse(text, CultureInfo.InvariantCulture, out _));
    }

    /// <summary>Value ticks thin to round multiples of their step, so zero keeps its label and the rest stay evenly spaced.</summary>
    internal static CaptionRow TickRow(IReadOnlyList<string> labels, IReadOnlyList<double> ticks, double fontSize)
    {
        var texts = labels.Select(label => label ?? "").ToArray();
        var counts = TickCounts(ticks, out var step);
        if (counts is not null && counts.Length != texts.Length) counts = null;
        long[] multipliers = counts is null ? [] : RoundMultipliers(step, counts.Max() - counts.Min(), [1, 2, 2.5, 4, 5]);
        // A step such as 3 has no round multiples, so its ticks thin by stride.
        if (multipliers.Length == 0 || multipliers[0] != 1) { counts = null; multipliers = []; }
        int zero = Enumerable.Range(0, Math.Min(texts.Length, ticks.Count)).FirstOrDefault(index => ticks[index] == 0, -1);
        return new CaptionRow
        {
            Captions = texts,
            Widths = texts.Select(text => text.Length == 0 ? 0 : ScreenWidth(text, fontSize)).ToArray(),
            Counts = counts,
            Multipliers = multipliers,
            Kept = zero >= 0 ? [zero] : [],
            Wanted = texts.Length == 0 ? [] : new[] { texts.Length - 1, 0 }.Distinct().ToArray(),
            EvenSteps = true,
            Gap = (AllNumbers(texts) ? NumberGap : ReadableGap) * fontSize / 11,
        };
    }

    /// <summary>The captions shown at one plot width. <paramref name="position"/> gives a center in px. <paramref name="startSlack"/> is
    /// how far the row's left end can move in as the type is zoomed.</summary>
    internal static Dictionary<int, CaptionAnchor> Place(CaptionRow row, Func<int, double> position, double minimumX, double maximumX,
        double startSlack = 0)
    {
        int n = row.Captions.Length;
        var placed = new Dictionary<int, CaptionAnchor>();
        if (n == 0) return placed;
        int first = Array.FindIndex(row.Captions, caption => caption.Length > 0);
        int last = Array.FindLastIndex(row.Captions, caption => caption.Length > 0);
        double slack = double.IsFinite(startSlack) && startSlack > 0 ? startSlack : 0;
        var left = new double[n];
        var right = new double[n];
        var anchors = new CaptionAnchor[n];
        var eligible = new bool[n];
        for (int i = 0; i < n; i++)
        {
            double width = row.Widths[i], center = position(i);
            (left[i], right[i], anchors[i]) = (center - width / 2, center + width / 2, CaptionAnchor.Center);
            // The box covers every place the left end can take as the type is zoomed.
            if (i == first && left[i] < minimumX + slack) (left[i], right[i], anchors[i]) = (minimumX, minimumX + slack + width, CaptionAnchor.Start);
            else if (i == last && right[i] > maximumX) (left[i], right[i], anchors[i]) = (maximumX - width, maximumX, CaptionAnchor.End);
            eligible[i] = row.Captions[i].Length > 0 && right[i] <= maximumX
                && left[i] >= (anchors[i] == CaptionAnchor.Start ? minimumX : minimumX + slack);
        }
        if (row.ShowAll)
        {
            for (int i = 0; i < n; i++) placed[i] = anchors[i];
            return placed;
        }
        bool Wraps() => n > 1 && row.WrapWidth?.Value + WrapGap <= Math.Abs(position(1) - position(0));
        if (!eligible.Any(value => value)) return Wraps() ? Wrapped() : placed;

        Dictionary<int, CaptionAnchor> Wrapped() =>
            Enumerable.Range(0, n).Where(index => row.Captions[index].Length > 0).ToDictionary(index => index, _ => CaptionAnchor.Wrap);
        bool Clear(int a, int b) => right[a] + row.Gap <= left[b] || right[b] + row.Gap <= left[a];
        bool Fits(List<int> indices)
        {
            bool inOrder = true;
            for (int z = 1; z < indices.Count; z++)
                if (left[indices[z - 1]] > left[indices[z]]) { inOrder = false; break; }
            if (inOrder)
            {
                for (int k = 1; k < indices.Count; k++)
                    if (right[indices[k - 1]] + row.Gap > left[indices[k]]) return false;
                return true;
            }
            var ordered = indices.OrderBy(index => left[index]).ToArray();
            for (int k = 1; k < ordered.Length; k++)
                if (right[ordered[k - 1]] + row.Gap > left[ordered[k]]) return false;
            return true;
        }
        List<int> Complete(List<int> chosen, IReadOnlyCollection<int> wanted)
        {
            var shown = new List<int>(chosen);
            var kept = new List<int>();
            foreach (var index in row.Kept)
            {
                if (!eligible[index] || kept.Any(other => !Clear(other, index))) continue;
                shown.RemoveAll(other => other != index && !kept.Contains(other) && !Clear(other, index));
                if (!shown.Contains(index)) shown.Add(index);
                kept.Add(index);
            }
            foreach (var index in wanted)
                if (eligible[index] && !shown.Contains(index) && shown.All(other => Clear(other, index))) shown.Add(index);
            return shown;
        }

        var named = Enumerable.Range(0, n).Where(index => row.Captions[index].Length > 0).ToArray();

        // Both edges, evenly spaced: the smallest stride that fits
        List<int>? edges = null;
        if (row.EdgeStrides && first < last && eligible[first] && eligible[last])
        {
            int[] places = row.SparseStrides && row.Counts is null ? named : Enumerable.Range(first, last - first + 1).ToArray();
            int span = places.Length - 1;
            for (int stride = 1; stride <= span; stride++)
            {
                if (span % stride != 0 || stride == span && span > 1 && !row.PreferEven || span / stride + 1 > row.Limit) continue;
                var chosen = Enumerable.Range(0, span / stride + 1).Select(k => places[k * stride]).ToList();
                if (!chosen.All(index => eligible[index]) || !Fits(chosen)) continue;
                edges = chosen;
                break;
            }
        }

        // Places is the most a step can show, int.MaxValue where that is not known.
        IEnumerable<(List<int> Chosen, int Places)> Candidates()
        {
            if (row.Counts is { } counts)
            {
                foreach (var multiplier in row.Multipliers)
                    yield return (Enumerable.Range(0, n).Where(index => eligible[index] && (counts[index] % multiplier + multiplier) % multiplier == 0).ToList(), int.MaxValue);
                yield break;
            }
            if (row.SparseStrides)
            {
                for (var stride = Math.Max(1, (int)Math.Ceiling((double)named.Length / row.Limit)); stride <= named.Length; stride++)
                    yield return (Enumerable.Range(0, (named.Length - 1) / stride + 1).Select(k => named[k * stride]).Where(index => eligible[index]).ToList(), (named.Length - 1) / stride + 1);
                yield break;
            }
            // From the kept caption, so it lies on every stride.
            int origin = (row.EvenSteps || row.WantedOnStep) && row.Kept.Length > 0 ? row.Kept[0] : 0;
            for (var stride = Math.Max(1, (int)Math.Ceiling((double)n / row.Limit)); stride <= n; stride++)
            {
                int start = origin % stride;
                yield return (Enumerable.Range(0, (n - 1 - start) / stride + 1).Select(k => start + k * stride).Where(index => eligible[index]).ToList(), (n - 1) / stride + 1);
            }
        }

        // A step is regular when its captions fit as they stand. On a PreferEven row each kept caption that drops a neighbor costs two
        // captions in the score.
        List<int>? best = null;
        int bestScore = 0;
        // A kept last caption can add one beside the step's places.
        int offStep = Math.Max(0, row.Kept.Length - 1);
        foreach (var (chosen, places) in Candidates())
        {
            if (row.PreferEven && best is not null && (long)places + offStep <= bestScore) break;
            // A round step without a caption can still show the kept one.
            if (chosen.Count == 0 && row.Counts is null) continue;
            var wanted = row.EvenSteps || row.WantedOnStep ? row.Wanted.Where(chosen.Contains).ToList() : row.Wanted.ToList();
            var unwanted = wanted.Count == 0 ? chosen : chosen.Where(index => !wanted.Contains(index)).ToList();
            bool regular = Fits(unwanted);
            var inner = !unwanted.Exists(index => Array.IndexOf(row.Kept, index) >= 0) ? unwanted
                : unwanted.Where(index => Array.IndexOf(row.Kept, index) < 0).ToList();
            if (row.EvenSteps && (!regular || row.Kept.Any(index => eligible[index] && !chosen.Contains(index)))) continue;
            if (!regular && !Fits(inner)) continue;
            var shown = Complete(inner, wanted);
            if (shown.Count == 0 || shown.Count > row.Limit) continue;
            if (row.PreferEven)
            {
                // The first caption counts where it is on the step, the kept last one only on a row without round steps.
                int drops = 0;
                for (int keptAt = 0; keptAt < row.Kept.Length; keptAt++)
                {
                    int keptIndex = row.Kept[keptAt];
                    if ((keptAt > 0 ? row.Counts is null : chosen.Contains(keptIndex)) && shown.Contains(keptIndex)
                        && chosen.Any(index => index != keptIndex && !wanted.Contains(index) && !shown.Contains(index)
                            && !Clear(index, keptIndex)))
                        drops++;
                }
                int score = shown.Count - 2 * drops;
                if (best is null || score > bestScore || score == bestScore && shown.Count > best.Count)
                    (best, bestScore) = (shown, score);
                continue;
            }
            if (best is null || shown.Count > best.Count || regular && shown.Count == best.Count) best = shown;
            if (regular) break;
        }
        if (edges is not null && (best is null || edges.Count >= best.Count)) best = edges;
        if (best is null)
        {
            best = Complete([], row.EvenSteps ? Array.Empty<int>() : row.Wanted).Take(row.Limit).ToList();
            if (best.Count == 0) best.Add(Array.FindIndex(eligible, value => value));
        }
        if (best.Count < named.Length && Wraps()) return Wrapped();
        foreach (var index in best) placed[index] = anchors[index];
        return placed;
    }

    /// <summary>Null unless the captions are whole numbers in equal steps. 1900 and 1901 give 1900 and 1901, 2001 and 2003 give 1000 and
    /// 1001.</summary>
    private static long[]? WholeNumberCounts(string[] captions)
    {
        int end = Array.FindLastIndex(captions, caption => caption.Length > 0) + 1;
        if (end < 2) return null;
        var values = new long[end];
        for (int i = 0; i < end; i++)
            if (!TryParseWhole(captions[i], out values[i])) return null;
        try
        {
            checked
            {
                long step = values[1] - values[0];
                if (step == 0) return null;
                for (int i = 2; i < end; i++)
                    if (values[i] - values[i - 1] != step) return null;
                long size = Math.Abs(step), offset = (values[0] % size + size) % size;
                var counts = new long[captions.Length];
                for (int i = 0; i < captions.Length; i++)
                    counts[i] = i < end ? (values[i] - offset) / size : counts[i - 1] + Math.Sign(step);
                return counts;
            }
        }
        catch (OverflowException) { return null; }
    }

    /// <summary>Also reads U+2212, the current culture's minus sign and the direction marks some cultures write with it.</summary>
    private static bool TryParseWhole(string text, out long value)
    {
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)) return true;
        static string Unmarked(string s) => s.Replace("‎", "").Replace("‏", "").Replace("؜", "");
        var plain = Unmarked(text);
        var negative = Unmarked(NumberFormatInfo.CurrentInfo.NegativeSign);
        if (negative.Length > 0 && negative != "-" && plain.StartsWith(negative, StringComparison.Ordinal)) plain = "-" + plain[negative.Length..];
        return long.TryParse(plain.Replace('−', '-'), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Each tick's place in a count of equal steps, so that zero is 0. Counts from the first tick where the ticks are no multiples
    /// of the step, and null where the steps differ.</summary>
    private static long[]? TickCounts(IReadOnlyList<double> ticks, out double step)
    {
        step = 0;
        if (ticks.Count < 2) return null;
        step = ticks[1] - ticks[0];
        if (!double.IsFinite(step) || step <= 0) return null;
        for (int i = 2; i < ticks.Count; i++)
            if (!(Math.Abs(ticks[i] - ticks[0] - i * step) <= step * 1e-6)) return null;
        double first = ticks[0] / step, start = Math.Round(first);
        long origin = Math.Abs(first - start) <= 1e-6 * Math.Max(1, Math.Abs(first)) && Math.Abs(start) < 1e15 ? (long)start : 0;
        return Enumerable.Range(0, ticks.Count).Select(index => origin + index).ToArray();
    }

    /// <summary>Whole multipliers that make the step round, up to the first beyond <paramref name="most"/>: 1, 2, 5, 10, 20, 25 and so on
    /// for a step of 1.</summary>
    private static long[] RoundMultipliers(double step, long most, double[] mantissas)
    {
        var multipliers = new List<long>();
        if (!double.IsFinite(step) || step <= 0) return [];
        var scale = Math.Pow(10, Math.Floor(Math.Log10(step)));
        for (int power = 0; power < 20 && (multipliers.Count == 0 || multipliers[^1] <= most); power++)
        {
            foreach (var mantissa in mantissas)
            {
                double multiplier = mantissa * Math.Pow(10, power) * scale / step, whole = Math.Round(multiplier);
                if (whole >= 1 && whole < 1e17 && Math.Abs(multiplier - whole) <= 1e-6 && (multipliers.Count == 0 || (long)whole > multipliers[^1]))
                    multipliers.Add((long)whole);
            }
        }
        return multipliers.ToArray();
    }
}
