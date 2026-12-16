using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fx.ControlKit.Charts;

/// <summary>Writes a chart as an HTML string without a stylesheet. Marks carry their values as native titles, except on Radar, Ohlc and
/// HighLow.</summary>
public static class ChartSvg
{
    /// <summary>The chart as an HTML string.</summary>
    public static string Markup(ChartType type, IReadOnlyList<ChartSeries> series, string? title = null, bool showLegend = true, string? width = "100%", string? height = "300px") =>
        Render(Parameters(type, series, title, showLegend, width, height));

    /// <summary>The chart as an HTML string, with more of the <see cref="ChartControl"/> parameters. Null options write the
    /// defaults.</summary>
    public static string Markup(ChartType type, IReadOnlyList<ChartSeries> series, ChartMarkupOptions? options)
    {
        // Two arguments bind to the other overload.
        if (options is null) return Markup(type, series);
        var parameters = Parameters(type, series, options.Title, options.ShowLegend, options.Width, options.Height);
        options.AddTo(parameters);
        return Render(parameters);
    }

    private static Dictionary<string, object?> Parameters(ChartType type, IReadOnlyList<ChartSeries> series, string? title, bool showLegend, string? width, string? height) => new()
    {
        ["Type"] = type,
        ["Series"] = series.ToList(),
        ["Title"] = title ?? "",
        ["Legend"] = new ChartLegend { Visible = showLegend },
        ["Width"] = width,
        ["Height"] = height,
        ["Animate"] = false,
        // A string cannot hover, so the marks keep their titles.
        ["ShowTooltips"] = false
    };

    private static string Render(Dictionary<string, object?> parameters)
    {
        using var services = new ServiceCollection().AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance).BuildServiceProvider();
        using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<ChartSvgHost>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["ChartParameters"] = parameters }));
            return root.ToHtmlString();
        }).GetAwaiter().GetResult();
    }
}

/// <summary>Passes the flag that selects the view-box drawing, which needs no stylesheet.</summary>
internal sealed class ChartSvgHost : ComponentBase
{
    [Parameter] public Dictionary<string, object?> ChartParameters { get; set; } = new();

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<CascadingValue<bool>>(0);
        builder.AddAttribute(1, "Name", ChartControl.StaticMarkupName);
        builder.AddAttribute(2, "Value", true);
        builder.AddAttribute(3, "IsFixed", true);
        builder.AddAttribute(4, "ChildContent", (RenderFragment)(chart =>
        {
            chart.OpenComponent<ChartControl>(0);
            var sequence = 1;
            foreach (var parameter in ChartParameters) chart.AddAttribute(sequence++, parameter.Key, parameter.Value);
            chart.CloseComponent();
        }));
        builder.CloseComponent();
    }
}
