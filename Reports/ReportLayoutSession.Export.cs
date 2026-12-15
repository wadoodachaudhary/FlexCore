using Fx.ControlKit.Grid;

namespace Fx.ControlKit.Reports;

public sealed partial class ReportLayoutSession
{
    /// <summary>One flat row for every selected source-record occurrence, with group context first and no printed totals or page furniture.</summary>
    public GridExportTable CreateDataExport() => CreateFlatDataExport();

    // One exported field: its page's text (CSV) and its typed value and format (XLSX). A value its page prints as a formula error
    // (a failing formula or group name) exports that text in both, rather than failing the export or leaving a blank cell.
    private (string Text, object? Value, string? Format) ExportCell(ReportDesignerElement element, int row)
    {
        object? value = null;
        var captured = false;
        var text = Format(element.Binding, row, element.FormatString, element.NativeDateTimeFormat, element.NativeNumberFormat,
            element.NativeNumericFormat, result => { value = result; captured = true; });
        if (!captured) return (text, text, element.FormatString);
        // A date group's name field with its own date components captures the period's date. Without a field format it reads
        // as the group's name does ("1/2003", "2003"), never as a day its page does not print.
        return value is DateTime && string.IsNullOrEmpty(element.FormatString) && GroupPeriodDate(element.Binding, row) is ({ }, var kind)
            ? (text, value, GroupDateExportFormat(kind)) : (text, value, EffectiveValueFormat(element.FormatString, value));
    }

}
