namespace Fx.ControlKit.Reports;

public sealed partial class ReportLayoutSession
{
    private readonly bool _loadSubreportsOnDemand;

    /// <summary>
    /// A new run of the same records, parameters and print time on this layout as it is now. It lays the report out
    /// again after its page changed (paper size or orientation) without reading the main records again; subreports
    /// are read again as the new run reaches them. Only a report's own run can be started again, not a drill view.
    /// </summary>
    public ReportLayoutSession Restart()
    {
        if (_parent is not null || _depth != 0 || _drillDownGroupLevel != 0)
            throw new InvalidOperationException("Only a report's own run can be started again.");
        return new(_layout, _flatSourceSchema, _parameters, _executeSubreport,
            new RuntimeState { PrintTime = _printTime, TolerateSubreportQueryError = _state.TolerateSubreportQueryError }, 0,
            loadSubreportsOnDemand: _loadSubreportsOnDemand);
    }
}
