using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;

namespace Fx.ControlKit.Reports;

public partial class ReportWriterControl
{
    /// <summary>Shows the page orientation button on the toolbar (default true).</summary>
    [Parameter] public bool ShowPageOrientation { get; set; } = true;

    private string _pageOrientationShown = nameof(ReportOrientation.Portrait);

    /// <summary>The main report's page as it is laid out; null when the report is not a positioned one.</summary>
    private ReportDesignerPage? MainReportPage =>
        Tabs.Count > 0 && Tabs[0] is { NativeSession: not null, SourceDefinition: not null, PositionedPage: { } page } ? page : null;

    /// <summary>The orientation of the main report's pages.</summary>
    public ReportOrientation PageOrientation => IsLandscape(MainReportPage?.Orientation ?? _pageOrientationShown)
        ? ReportOrientation.Landscape : ReportOrientation.Portrait;

    private string PageOrientationValue => PageOrientation.ToString();

    // The choice turns the main report's pages, so it is offered on the main report's own tab.
    private bool CanSetPageOrientation => !IsLoading && ActiveTabIndex == 0 && MainReportPage is not null;

    private static bool IsLandscape(string? orientation) =>
        string.Equals(orientation, nameof(ReportOrientation.Landscape), StringComparison.OrdinalIgnoreCase);

    private ReportOrientation OtherPageOrientation =>
        PageOrientation == ReportOrientation.Landscape ? ReportOrientation.Portrait : ReportOrientation.Landscape;

    private string PageOrientationTitle => $"Page orientation: {PageOrientationValue}. Click for {OtherPageOrientation}.";

    // The button shows the page as it is; a click turns it.
    private Task ChromeOnTogglePageOrientation() => SetPageOrientationAsync(OtherPageOrientation);

    /// <summary>
    /// Turns the main report's page and lays the report out again from the records it already holds: the query is not
    /// sent again. The paper and margins stay; a wide object, such as a cross-tab, takes the width the turned page
    /// gives it. Drill-down tabs close, as on Refresh. Print and every export follow the turned page. A report that is
    /// not a positioned one, or a page the margins leave no room on, stays as it is.
    /// </summary>
    public async Task SetPageOrientationAsync(ReportOrientation orientation)
    {
        if (Tabs.Count == 0 || Tabs[0] is not { NativeSession: { } session, SourceDefinition: { } definition, PositionedPage: { } page } main)
            return;
        var wanted = orientation.ToString();
        if (IsLandscape(page.Orientation) == IsLandscape(wanted))
            return;

        var before = (page.Orientation, page.ContentWidthTwips, page.ContentHeightTwips, definition.Orientation);
        void Restore()
        {
            (page.Orientation, page.ContentWidthTwips, page.ContentHeightTwips, definition.Orientation) = before;
            _pageOrientationShown = before.Item1;
        }

        ReportDesignerEditing.SetOrientation(page, wanted);
        if (ReportDesignerEditing.ValidatePage(page) is { } problem)
        {
            Restore();
            StatusMessage = $"The page cannot be turned: {problem}";
            await InvokeAsync(StateHasChanged);
            return;
        }
        definition.Orientation = orientation;
        _pageOrientationShown = wanted;

        var earlierTabs = Tabs.ToList();
        var zoom = ZoomLevel;
        CancelNativeLoad();
        _nativeLoad = new();
        var token = _nativeLoad.Token;
        var version = _nativeNavigationVersion;
        IsLoading = true;
        ErrorMessage = null;
        ClearPdfPreview();
        Tabs.Clear();
        ActiveTabIndex = 0;
        DropLeftPrintMark();
        await InvokeAsync(StateHasChanged);

        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var next = session.Restart();
            var (result, estimator, estimatedPages) = await PaginateFirstPagesAsync(next, token);
            token.ThrowIfCancellationRequested();
            Tabs.Add(new ReportTab { Title = main.Title, Pages = result.Pages, PageSnapshots = result.Snapshots, Orientation = orientation, PositionedPage = page,
                CreateDataExport = next.CreateDataExport, NativeSession = next, Tree = result.Tree, SourceDefinition = definition,
                IsPaginationComplete = result.IsComplete, PageEstimator = estimator, EstimatedPageCount = estimatedPages,
                RuntimeDiagnostics = definition.RuntimeDiagnostics.Concat(result.Diagnostics).Distinct().ToList() });
            ZoomLevel = zoom;
            Logger.LogInformation("Native report laid out {Orientation}: {Title} ({Pages} pages, {ElapsedMs} ms)",
                wanted, definition.Title, result.Snapshots.Count, started.ElapsedMilliseconds);
            OnRenderComplete?.Invoke();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // The report stays as it was shown, on its earlier page.
            Logger.LogError(ex, "Failed to lay out the report {Orientation}: {Title}", wanted, definition.Title);
            Restore();
            Tabs.Clear();
            Tabs.AddRange(earlierTabs);
            ActiveTabIndex = 0;
            StatusMessage = $"The page could not be turned: {ex.Message}";
        }
        finally
        {
            if (version == _nativeNavigationVersion)
            {
                IsLoading = false;
                await InvokeAsync(StateHasChanged);
            }
        }
    }
}
