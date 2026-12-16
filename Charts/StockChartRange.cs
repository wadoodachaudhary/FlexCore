namespace Fx.ControlKit.Charts;
public sealed record StockChartRange(DateTime Start, DateTime End);
/// <summary>A period button of <see cref="StockChartControl"/>, ending on the last date of the data.</summary> <param name="Label">Text of
/// the button.</param> <param name="Months">Length in months.</param> <param name="YearToDate">Starts on January 1 of the last year
/// instead.</param>
public sealed record StockChartPeriod(string Label, int Months, bool YearToDate = false)
{
    /// <summary>1M, 3M, 6M, YTD and 1Y.</summary>
    public static IReadOnlyList<StockChartPeriod> Standard { get; } = [new("1M", 1), new("3M", 3), new("6M", 6), new("YTD", 0, true), new("1Y", 12)];
}
