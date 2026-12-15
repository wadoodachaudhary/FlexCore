using System.Globalization;
using System.Text.RegularExpressions;

namespace Fx.ControlKit.Reports;

public sealed partial class ReportLayoutSession
{
    private sealed record AnalyticalExportColumn(string Reference, string Caption, string Format, int WidthTwips);
    private sealed record AnalyticalExportCell(string Text, object? Value, string? Format);

    private AnalyticalExportCell AnalyticalCell(AnalyticalExportColumn column, object? value)
    {
        if (value is null or DBNull) return new("", null, column.Format);
        var format = EffectiveValueFormat(column.Format, value);
        if (format.Length == 0 && value is DateTime && ReferenceType(column.Reference)?.BaseType == CrystalBaseType.Date) format = "d";
        var text = format == "Yes/No" && value is bool boolean ? boolean ? "Yes" : "No"
            : value is IFormattable formattable ? formattable.ToString(format.Length == 0 ? null : format, CultureInfo.CurrentCulture) ?? ""
            : Convert.ToString(value, CultureInfo.CurrentCulture) ?? "";
        return new(text, value, format);
    }

    private static string AnalyticalCaption(string reference)
    {
        var caption = reference.Trim().Trim('{', '}').TrimStart('@', '?');
        var separator = caption.LastIndexOf('.');
        if (separator >= 0) caption = caption[(separator + 1)..];
        caption = caption.Replace('_', ' ');
        caption = Regex.Replace(caption, "([A-Z]+)([A-Z][a-z])", "$1 $2");
        caption = Regex.Replace(caption, "([a-z0-9])([A-Z])", "$1 $2");
        return string.IsNullOrWhiteSpace(caption) ? "Value" : caption.Trim();
    }
}
