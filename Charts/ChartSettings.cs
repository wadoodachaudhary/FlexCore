using System.Globalization;

namespace Fx.ControlKit.Charts;

/// <summary>Defaults for every chart under it. Cascade it by name: <c>&lt;CascadingValue Name="@ChartSettings.CascadeName"
/// Value="_settings"&gt;</c>. A chart's own parameter wins.</summary> <remarks>Cascades do not merge: an inner one replaces the outer one
/// whole. Copy the outer one to change a member: <c>_outer with { Culture = culture }</c>.</remarks>
public sealed record ChartSettings
{
    /// <summary>Name for the cascading value that carries the settings.</summary>
    public const string CascadeName = "FxChartSettings";

    /// <summary>Default words for every chart under the cascade.</summary>
    public ChartWords? Words { get; init; }

    /// <summary>Default number culture for every chart under the cascade.</summary>
    public CultureInfo? Culture { get; init; }

    /// <summary>Default keyboard path for every chart under the cascade.</summary>
    public ChartKeyboard? Keyboard { get; init; }

    /// <summary>Default data table for every chart under the cascade.</summary>
    public ChartDataTable? DataTable { get; init; }

    /// <summary>Default entrance animation for every chart under the cascade.</summary>
    public bool? Animate { get; init; }
}
