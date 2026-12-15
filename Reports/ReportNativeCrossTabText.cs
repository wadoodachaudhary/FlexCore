using System.Text;
using Fx.ControlKit.Grid;

namespace Fx.ControlKit.Reports;

internal static class ReportNativeCrossTabText
{
    // A value can fit Crystal's realized print font but exceed the browser's
    // authored em. Preserve its value and frame, using the existing print-width
    // policy only when the browser would otherwise clip it.
    internal static string PreviewValue(string text, ReportNativeCrossTabCellStyle? style, int widthTwips)
    {
        var html = ReportObjectRenderer.Encode(text);
        if (style is null || style.TextRotation != 0 || text.Length == 0 || text.Any(char.IsControl)) return html;
        var element = new ReportDesignerElement { Kind = "Field", FontFamily = style.FontFamily, FontSize = style.FontSize,
            Bold = style.Bold, Italic = style.Italic, UseCrystalScreenMetrics = true };
        var available = Math.Max(0, widthTwips - style.TextInsetTwips) / 15d;
        try
        {
            var family = NativePdfFont.AuthoredFamily(style.FontFamily, style.Bold, style.Italic);
            var css = NativePdfPage.MeasureText(text, (double)style.FontSize, family, style.Bold, style.Italic) * 96 / 72;
            if (css > available && available > 1 && ReportPdfExport.LegacyTextWidth(element, text) is { } points)
            {
                var painted = points * 96 / 72;
                var fit = painted > available ? painted : Math.Min(painted, available - 1);
                var decoration = style.Underline ? "text-decoration:underline;" : "";
                html = $"<span data-fx-native-fit=\"true\" style=\"display:inline-block;width:{ReportObjectRenderer.Number(css)}px;margin-right:{ReportObjectRenderer.Number(fit - css)}px;"
                    + $"text-align:left;transform-origin:left;transform:scaleX({(fit / css).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)});{decoration}\">{html}</span>";
            }
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException or FileNotFoundException)
        { /* A missing optional PDF font does not prevent the browser from drawing its installed face. */ }
        // Chromium starts an overflowing preformatted line at the left even
        // with text-align:right. Keep the final digits anchored at the right.
        return style.Alignment == "right" ? $"<span style=\"float:right;width:max-content;\">{html}</span>" : html;
    }

    internal static double LineHeight(ReportNativeCrossTabCellStyle style)
    {
        var family = NativePdfFont.AuthoredFamily(style.FontFamily, style.Bold, style.Italic);
        var font = NativePdfFont.Resolve(family, style.Bold, style.Italic);
        return (font.Ascent - font.Descent) / 1000 * (double)style.FontSize;
    }

    internal static string ClipRowLabel(string text, ReportNativeCrossTabCellStyle? style, int cellWidth, int padding)
    {
        var width = style?.ClipWidthTwips is > 0 ? Math.Min(cellWidth, style.ClipWidthTwips) : cellWidth;
        var available = Math.Max(0, width - 2 * padding);
        if (style is null || text.Length == 0) return text;
        var element = new ReportDesignerElement { Kind = "Field", FontFamily = style.FontFamily, FontSize = style.FontSize,
            Bold = style.Bold, Italic = style.Italic, UseCrystalScreenMetrics = true };
        // Row labels paint with the same realized print font as values. Using
        // authored device advances here discarded characters that Crystal fits.
        if (ReportPdfExport.LegacyTextWidth(element, text) is not { } measured)
            return Clip(text, style, available);
        if (measured <= available / 20d) return text;
        var prefix = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            var candidate = prefix.ToString() + rune;
            if (ReportPdfExport.LegacyTextWidth(element, candidate) is not { } length)
                return Clip(text, style, available);
            if (length > available / 20d) break;
            prefix.Append(rune);
        }
        return prefix.ToString();
    }

    internal static string Wrap(string text, ReportNativeCrossTabCellStyle? style, int widthTwips)
    {
        if (style is null) return text;
        var lines = new List<string>();
        foreach (var paragraph in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = "";
            foreach (var word in paragraph.Split(' '))
            {
                var candidate = line.Length == 0 ? word : line + " " + word;
                if (line.Length > 0 && Clip(candidate, style, widthTwips) != candidate) { lines.Add(line); line = word; }
                else line = candidate;
            }
            lines.Add(line);
        }
        return string.Join("\n", lines);
    }

    internal static string Clip(string text, ReportNativeCrossTabCellStyle? style, int availableTwips)
    {
        if (style is null || string.IsNullOrEmpty(text)) return text;
        var font = CrystalDeviceFont.Resolve(style.FontFamily, style.Bold, style.Italic);
        if (font is null) return text;
        var ppem = (int)Math.Round((double)style.FontSize * CrystalDeviceText.DeviceDpi / 72, MidpointRounding.AwayFromZero);
        var limit = Math.Max(0, (long)Math.Floor(availableTwips * (double)CrystalDeviceText.DeviceDpi / 1440) + 1);
        var used = 0L; var prefix = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (!rune.IsBmp) return text;
            var advance = font.DeviceAdvance((char)rune.Value, ppem);
            if (advance < 0) return text;
            if (used + advance > limit) break;
            used += advance; prefix.Append(rune);
        }
        return prefix.ToString();
    }
}
