using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Fx.ControlKit.Reports;

/// <summary>
/// In-memory design model for a Crystal Reports XML layout. The model keeps the
/// Crystal band/object structure but is intentionally UI-friendly for Blazor.
/// </summary>
public sealed class ReportDesignerDocument
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Untitled Report";
    /// <summary>Report summary comments and author (Crystal's ReportComments / FileAuthor special fields).</summary>
    public string Comments { get; set; } = "";
    public string Author { get; set; } = "";
    /// <summary>The report file's own path (Crystal's File Path and Name) and the UTC time stamps saved with it; the modification date Crystal
    /// prints is <see cref="Created"/>, which its designer rewrites on every save. Blank or null when the source carries none.</summary>
    public string ReportFilePath { get; set; } = "";
    public DateTime? Created { get; set; }
    public DateTime? LastSaved { get; set; }
    public string SourceName { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public ReportDesignerPage Page { get; set; } = new();
    public List<ReportDesignerDataTable> DataSources { get; set; } = new();
    public List<ReportDesignerSection> Sections { get; set; } = new();
    public List<ReportDesignerField> Fields { get; set; } = new();
    public List<ReportDesignerParameter> Parameters { get; set; } = new();
    public List<ReportDesignerGroup> Groups { get; set; } = new();
    public List<ReportDesignerSort> Sorts { get; set; } = new();
    public List<ReportDesignerSummary> Summaries { get; set; } = new();
    public List<ReportDesignerRunningTotal> RunningTotals { get; set; } = new();
    public List<ReportDesignerFilter> Filters { get; set; } = new();
    public List<ReportDesignerSubreport> Subreports { get; set; } = new();
    public List<ReportDesignerDataLink> Links { get; set; } = new();
    public string CustomSql { get; set; } = "";
    public string RecordSelectionFormula { get; set; } = "";
    public bool IsDirty { get; set; }
    public string StatusMessage { get; set; } = "";

    internal XDocument? SourceDocument { get; set; }
    internal ReportDesignerDocument? OriginalDesign { get; set; }
    internal Dictionary<string, XElement> SourceItems { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, XElement> SourceSections { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, XElement> SourceObjects { get; } = new(StringComparer.Ordinal);

    public IEnumerable<ReportDesignerElement> Elements => Sections.SelectMany(section => section.Elements);

    public static ReportDesignerDocument CreateBlank(string title = "Untitled Report")
    {
        var document = new ReportDesignerDocument
        {
            Title = title,
            SourceName = title
        };

        document.Sections.AddRange(new[]
        {
            // Crystal greys New Page Before on for the report header, and Print at Bottom plus New Page After on for the page footer.
            new ReportDesignerSection { Id = "report-header", Name = "ReportHeaderSection1", Kind = "ReportHeader", AreaName = "ReportHeaderArea1", HeightTwips = 540, NewPageBefore = true },
            new ReportDesignerSection { Id = "page-header", Name = "PageHeaderSection1", Kind = "PageHeader", AreaName = "PageHeaderArea1", HeightTwips = 480 },
            new ReportDesignerSection { Id = "detail", Name = "DetailSection1", Kind = "Detail", AreaName = "DetailArea1", HeightTwips = 360 },
            new ReportDesignerSection { Id = "report-footer", Name = "ReportFooterSection1", Kind = "ReportFooter", AreaName = "ReportFooterArea1", HeightTwips = 480 },
            new ReportDesignerSection { Id = "page-footer", Name = "PageFooterSection1", Kind = "PageFooter", AreaName = "PageFooterArea1", HeightTwips = 420, PrintAtBottomOfPage = true, NewPageAfter = true }
        });

        return document;
    }

    public static ReportDesignerDocument CreateFromWizard(ReportCreationWizardResult wizard)
    {
        ArgumentNullException.ThrowIfNull(wizard);

        var title = string.IsNullOrWhiteSpace(wizard.Title) ? "Untitled Report" : wizard.Title.Trim();
        var document = CreateBlank(title);
        document.Id = Guid.NewGuid().ToString("N");
        document.SourceName = $"{title}.xml";
        document.SourcePath = "";
        document.StatusMessage = "Created by report wizard.";
        document.DataSources = wizard.SelectedTables.Select(CloneTable).ToList();
        document.Fields = BuildWizardFields(wizard).ToList();
        document.Groups = wizard.GroupFields
            .Select((field, index) => new ReportDesignerGroup
            {
                Name = $"Group #{index + 1}: {field.DisplayName}",
                Condition = field.Reference,
                SortDirection = "Ascending"
            })
            .ToList();
        document.Summaries = wizard.Summaries.Select(CloneSummary).ToList();
        foreach (var summary in wizard.Summaries.Where(summary => string.IsNullOrWhiteSpace(summary.GroupName)))
            foreach (var group in document.Groups)
                document.Summaries.Add(new ReportDesignerSummary
                {
                    Field = CloneField(summary.Field), Operation = summary.Operation, GroupName = group.Condition
                });
        document.Filters = wizard.Filters.Select(CloneFilter).ToList();
        document.Links = wizard.Links.Select(CloneLink).ToList();
        document.CustomSql = wizard.CustomSql ?? "";

        var displayFields = wizard.DisplayFields.Count > 0
            ? wizard.DisplayFields.ToList()
            : document.Fields.Where(field => !field.IsFormula).Take(5).ToList();

        document.Sections = BuildWizardSections(document, displayFields, wizard);
        ApplyWizardTemplate(document, wizard.TemplateName);
        document.IsDirty = true;
        return document;
    }

    private static IEnumerable<ReportDesignerField> BuildWizardFields(ReportCreationWizardResult wizard)
    {
        var fields = new Dictionary<string, ReportDesignerField>(StringComparer.OrdinalIgnoreCase);

        foreach (var field in wizard.SelectedTables.SelectMany(table => table.Fields)
                     .Concat(wizard.DisplayFields)
                     .Concat(wizard.GroupFields)
                     .Concat(wizard.Summaries.Select(summary => summary.Field))
                     .Concat(wizard.Filters.Select(filter => filter.Field)))
        {
            fields[field.DisplayName] = CloneField(field);
        }

        return fields.Values;
    }

    private static List<ReportDesignerSection> BuildWizardSections(
        ReportDesignerDocument document,
        List<ReportDesignerField> displayFields,
        ReportCreationWizardResult wizard)
    {
        var sections = new List<ReportDesignerSection>();
        var reportHeader = NewSection("report-header", "ReportHeaderSection1", "ReportHeader", 420);
        var pageHeader = NewSection("page-header-a", "PageHeaderSection1", "PageHeader", 780);
        var columnHeader = NewSection("page-header-b", "PageHeaderSection2", "PageHeader", 360);
        var detail = NewSection("detail", "DetailSection1", "Detail", 360);
        var reportFooter = NewSection("report-footer", "ReportFooterSection1", "ReportFooter", 480);
        var pageFooter = NewSection("page-footer", "PageFooterSection1", "PageFooter", 360);

        sections.Add(reportHeader);
        sections.Add(pageHeader);
        sections.Add(columnHeader);

        AddText(pageHeader, "ReportTitle", document.Title, 240, 180, 4320, 420, 22m, true, "#5b789c");
        AddText(pageHeader, "ReportDescriptionLabel", "Report Description:", 240, 600, 1800, 300, 11m, false, "#5b789c");
        AddText(pageHeader, "ReportComments", "Report Comments", 240, 900, 2400, 300, 10m, false, "#202020");

        var groupHeaderSections = new List<ReportDesignerSection>();
        var groupFooterSections = new List<ReportDesignerSection>();
        for (var index = 0; index < wizard.GroupFields.Count; index++)
        {
            var field = wizard.GroupFields[index];
            var groupHeader = NewSection($"group-header-{index + 1}", $"GroupHeaderSection{index + 1}", "GroupHeader", 560);
            var groupFooter = NewSection($"group-footer-{index + 1}", $"GroupFooterSection{index + 1}", "GroupFooter", 420);
            groupHeader.AreaName = $"GroupHeaderArea{index + 1}";
            groupFooter.AreaName = $"GroupFooterArea{index + 1}";
            groupHeader.GroupId = groupFooter.GroupId = document.Groups[index].Id;
            AddText(groupHeader, $"GroupHeaderLabel{index + 1}", $"Group #{index + 1}: {field.Name}", 240, 150, 4200, 360, 20m, true, "#5b789c");
            groupHeaderSections.Add(groupHeader);
            groupFooterSections.Insert(0, groupFooter);
        }

        foreach (var groupHeader in groupHeaderSections)
            sections.Add(groupHeader);

        AddColumnObjects(columnHeader, detail, displayFields, document.Page.ContentWidthTwips);
        sections.Add(detail);

        foreach (var groupFooter in groupFooterSections)
        {
            var groupIndex = groupHeaderSections.Count - groupFooterSections.IndexOf(groupFooter) - 1;
            AddSummaryObjects(groupFooter, document.Summaries.Where(summary => summary.GroupName == document.Groups[groupIndex].Condition).ToList(), document.Page.ContentWidthTwips);
            sections.Add(groupFooter);
        }

        AddSummaryObjects(reportFooter, document.Summaries.Where(summary => string.IsNullOrWhiteSpace(summary.GroupName)).ToList(), document.Page.ContentWidthTwips);
        sections.Add(reportFooter);
        sections.Add(pageFooter);

        AddText(pageFooter, "PageNumber", "Page 1", document.Page.ContentWidthTwips - 1440, 120, 1200, 240, 9m, false, "#707070");
        return sections;
    }

    private static ReportDesignerSection NewSection(string id, string name, string kind, int heightTwips)
    {
        return new ReportDesignerSection
        {
            Id = id,
            Name = name,
            Kind = kind,
            AreaName = $"{kind}Area",
            HeightTwips = heightTwips,
            KeepTogether = true
        };
    }

    private static void AddColumnObjects(
        ReportDesignerSection columnHeader,
        ReportDesignerSection detail,
        List<ReportDesignerField> fields,
        int contentWidthTwips)
    {
        if (fields.Count == 0)
            return;

        var usableWidth = Math.Max(3600, contentWidthTwips - 480);
        var columnWidth = Math.Clamp(usableWidth / fields.Count, 1200, 2700);
        var left = 240;

        foreach (var field in fields)
        {
            AddText(columnHeader, $"{field.Name}Heading", field.Name, left, 120, columnWidth - 90, 260, 10m, true, "#ffffff", "#5b789c", "FieldHeading");
            AddField(detail, $"{field.Name}Value", field, left, 90, columnWidth - 90, 260);
            left += columnWidth;
        }
    }

    private static void AddSummaryObjects(ReportDesignerSection section, List<ReportDesignerSummary> summaries, int contentWidthTwips)
    {
        if (summaries.Count == 0)
            return;

        var top = 90;
        foreach (var summary in summaries)
        {
            section.Elements.Add(new ReportDesignerElement
            {
                SectionId = section.Id, Name = $"Summary{summary.Field.Name}{section.Elements.Count}", Kind = "Field",
                Binding = ReportDesignerXmlSerializer.SummaryBinding(summary), LeftTwips = 240, TopTwips = top,
                WidthTwips = Math.Max(240, contentWidthTwips - 720), HeightTwips = 260, FontSize = 10m, Bold = true
            });
            top += 280;
        }
    }

    private static void AddText(
        ReportDesignerSection section,
        string name,
        string text,
        int left,
        int top,
        int width,
        int height,
        decimal fontSize,
        bool bold,
        string color,
        string background = "transparent",
        string kind = "Text")
    {
        section.Elements.Add(new ReportDesignerElement
        {
            Id = Guid.NewGuid().ToString("N"),
            SectionId = section.Id,
            Name = name,
            Kind = kind,
            Text = text,
            LeftTwips = left,
            TopTwips = top,
            WidthTwips = width,
            HeightTwips = height,
            FontFamily = "Arial",
            FontSize = fontSize,
            Bold = bold,
            TextColor = color,
            BackgroundColor = background
        });
    }

    private static void AddField(
        ReportDesignerSection section,
        string name,
        ReportDesignerField field,
        int left,
        int top,
        int width,
        int height)
    {
        section.Elements.Add(new ReportDesignerElement
        {
            Id = Guid.NewGuid().ToString("N"),
            SectionId = section.Id,
            Name = name,
            Kind = "Field",
            Binding = field.Reference,
            LeftTwips = left,
            TopTwips = top,
            WidthTwips = width,
            HeightTwips = height,
            FontFamily = "Arial",
            FontSize = 10m,
            TextColor = "#000000"
        });
    }

    private static void ApplyWizardTemplate(ReportDesignerDocument document, string templateName)
    {
        if (string.IsNullOrWhiteSpace(templateName) || string.Equals(templateName, "No Template", StringComparison.OrdinalIgnoreCase))
            return;

        var useBlue = templateName.Contains("Blue", StringComparison.OrdinalIgnoreCase)
            || templateName.Contains("Block", StringComparison.OrdinalIgnoreCase);
        if (!useBlue)
            return;

        foreach (var section in document.Sections)
        {
            foreach (var element in section.Elements.Where(element => element.Kind == "FieldHeading"))
            {
                element.BackgroundColor = "#5b789c";
                element.TextColor = "#ffffff";
                element.Bold = true;
            }
        }
    }

    private static ReportDesignerDataTable CloneTable(ReportDesignerDataTable table)
    {
        return new ReportDesignerDataTable
        {
            Id = table.Id,
            Name = table.Name,
            SourceName = table.SourceName,
            CommandText = table.CommandText,
            Schema = table.Schema,
            DataFile = table.DataFile,
            Fields = table.Fields.Select(CloneField).ToList()
        };
    }

    private static ReportDesignerField CloneField(ReportDesignerField field)
    {
        return new ReportDesignerField
        {
            Id = field.Id,
            Name = field.Name,
            Table = field.Table,
            LongName = field.LongName,
            Formula = field.Formula,
            Expression = field.Expression,
            Syntax = field.Syntax,
            Type = field.Type,
            IsFormula = field.IsFormula,
            CrystalBinding = field.CrystalBinding
        };
    }

    private static ReportDesignerFilter CloneFilter(ReportDesignerFilter filter)
    {
        return new ReportDesignerFilter
        {
            Field = CloneField(filter.Field),
            Operator = filter.Operator,
            Value = filter.Value
        };
    }

    private static ReportDesignerSummary CloneSummary(ReportDesignerSummary summary)
    {
        return new ReportDesignerSummary
        {
            Id = summary.Id,
            Field = CloneField(summary.Field),
            Operation = summary.Operation,
            GroupName = summary.GroupName
        };
    }

    private static ReportDesignerDataLink CloneLink(ReportDesignerDataLink link)
    {
        return new ReportDesignerDataLink
        {
            Id = link.Id,
            LeftTable = link.LeftTable,
            LeftField = link.LeftField,
            RightTable = link.RightTable,
            RightField = link.RightField,
            JoinType = link.JoinType, Comparison = link.Comparison
        };
    }
}

public sealed class ReportDesignerPage
{
    public string Orientation { get; set; } = "Portrait";
    public string PaperSize { get; set; } = "PaperLetter";
    public int ContentWidthTwips { get; set; } = 11520;
    public int ContentHeightTwips { get; set; } = 15120;
    public int MarginLeftTwips { get; set; } = 720;
    public int MarginTopTwips { get; set; } = 720;
    public int MarginRightTwips { get; set; } = 720;
    public int MarginBottomTwips { get; set; } = 720;
    /// <summary>Crystal "No Printer": the report's text objects and growing fields are laid out at 96-dpi screen metrics.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoPrinter { get; set; }
}

public sealed class ReportDesignerSection
{
    private string? _id;
    /// <summary>A fresh id unless one is assigned; generated on first read, so copies that take the source's id pay for none.</summary>
    public string Id { get => _id ??= Guid.NewGuid().ToString("N"); set => _id = value; }
    public string SourceKey { get; set; } = "";
    public string Name { get; set; } = "Section";
    public string Kind { get; set; } = "Detail";
    public string AreaName { get; set; } = "";
    public string AreaId { get; set; } = "";
    public string GroupId { get; set; } = "";
    public int HeightTwips { get; set; } = 360;
    public bool HideForDrillDown { get; set; }
    public bool IsSuppressed { get; set; }
    /// <summary>Crystal section suppress formula (x+2), such as <c>OnFirstRecord</c>. Empty means no formula.</summary>
    public string SuppressFormula { get; set; } = "";
    public bool PrintAtBottomOfPage { get; set; }
    public bool SuppressIfBlank { get; set; }
    public bool UnderlayFollowingSections { get; set; }
    public bool ReadOnly { get; set; }
    public bool RelativePositions { get; set; }
    public bool NewPageBefore { get; set; }
    public bool NewPageAfter { get; set; }
    public bool ResetPageNumberAfter { get; set; }
    // Effective owning-area flags stay independent of child-section suppression during pagination.
    internal ReportLayoutArea? RuntimeArea { get; set; }
    public bool KeepTogether { get; set; } = true;
    public string BackgroundColor { get; set; } = "#ffffff";
    public List<ReportDesignerElement> Elements { get; set; } = new();
}

public sealed class ReportDesignerElement
{
    public ReportDesignerElement() : this(new ReportObjectVisual(), new ReportDesignerHighlightRule()) { }
    // Clones bring their own visual and rule; the default constructor would otherwise build two that are thrown away.
    private ReportDesignerElement(ReportObjectVisual visual, ReportDesignerHighlightRule highlightRule) { Visual = visual; HighlightRule = highlightRule; }
    private string? _id;
    /// <summary>A fresh id unless one is assigned; generated on first read, so copies that take the source's id pay for none.</summary>
    public string Id { get => _id ??= Guid.NewGuid().ToString("N"); set => _id = value; }
    public string SourceKey { get; set; } = "";
    public string SectionId { get; set; } = "";
    public string Name { get; set; } = "Object";
    public string LineEndSection { get; set; } = "";
    public int LineEndTop { get; set; }
    public string Kind { get; set; } = "Text";
    public string Text { get; set; } = "";
    public string Binding { get; set; } = "";
    public string SubreportName { get; set; } = "";
    public string SubreportXmlPath { get; set; } = "";
    /// <summary>Crystal's "Subreport Preview Tab" caption, when the Format Editor's formula set one.</summary>
    public string SubreportTabText { get; set; } = "";
    public int LeftTwips { get; set; }
    public int TopTwips { get; set; }
    public int WidthTwips { get; set; } = 1440;
    public int HeightTwips { get; set; } = 240;
    public string FontFamily { get; set; } = "Arial";
    public decimal FontSize { get; set; } = 10m;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Underline { get; set; }
    public string TextColor { get; set; } = "#000000";
    public string BackgroundColor { get; set; } = "transparent";
    public string HorizontalAlignment { get; set; } = "Default";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int TextRotation { get; set; }
    internal bool HasRotatedText => TextRotation is 90 or 270 && Kind is "Text" or "Field" or "FieldHeading";

    // The printed box stays on the page. Line layout uses its perpendicular dimension.
    internal ReportDesignerElement TextLayoutFrame()
    {
        if (!HasRotatedText) return this;
        var frame = (ReportDesignerElement)MemberwiseClone();
        frame.TextRotation = 0;
        (frame.WidthTwips, frame.HeightTwips) = (HeightTwips, WidthTwips);
        frame.Visual = Visual.Clone();
        var v = frame.Visual;
        (v.LeftLine, v.TopLine, v.RightLine, v.BottomLine) = TextRotation == 90
            ? (Visual.BottomLine, Visual.LeftLine, Visual.TopLine, Visual.RightLine)
            : (Visual.TopLine, Visual.RightLine, Visual.BottomLine, Visual.LeftLine);
        return frame;
    }
    public bool IsSuppressed { get; set; }
    public bool CanGrow { get; set; }
    /// <summary>Authored maximum text lines when growing; zero means unlimited.</summary>
    public bool InterpretHtml { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool InterpretRtf { get; set; }
    public int MaxNumberOfLines { get; set; }
    /// <summary>Hide consecutive equal field values in printed sections, preserving their space and underlying data.</summary>
    public bool SuppressIfDuplicate { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SuppressEmbeddedFieldBlankLines { get; set; }
    public string FormatString { get; set; } = "";
    public ReportNativeDateTimeFormat? NativeDateTimeFormat { get; set; }
    public ReportNativeNumberFormat? NativeNumberFormat { get; set; }
    public ReportNativeNumericFormat? NativeNumericFormat { get; set; }
    /// <summary>Use integral 96-DPI em heights for converted Crystal screen layouts, without changing authored point sizes.</summary>
    public bool UseCrystalScreenMetrics { get; set; }
    /// <summary>The report was authored with no printer: text objects and growing fields lay out at 96-dpi screen metrics.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoPrinterLayout { get; set; }
    public bool LockFormat { get; set; }
    public bool LockSizePosition { get; set; }
    public int IndentTwips { get; set; }
    public ReportDesignerHighlightRule HighlightRule { get; set; }
    public ReportObjectVisual Visual { get; set; }
    public ReportAnalysisDefinition? Analysis { get; set; }
    /// <summary>A label-only chart's stamp (see <see cref="ReportChartMarker"/>); null for every other object. A chart
    /// that has data bindings (<see cref="Analysis"/>) prints as that chart in the viewer and both exports, so it has no
    /// stamp: Crystal's Chart Expert replaces the label-only drawing the same way.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ReportChartMarker? ChartMarker { get => Analysis is null ? _chartMarker : null; set => _chartMarker = value; }
    private ReportChartMarker? _chartMarker;

    public string DisplayText
    {
        get
        {
            if (string.Equals(Kind, "Subreport", StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(SubreportName) ? "Subreport" : SubreportName;

            if (!string.IsNullOrWhiteSpace(Text))
                return Text;

            return string.IsNullOrWhiteSpace(Binding) ? Name : Binding;
        }
    }

    public ReportDesignerElement CloneFor(string sectionId, string name)
    {
        return new ReportDesignerElement(Visual.Clone(), HighlightRule.Clone())
        {
            SourceKey = SourceKey,
            LineEndSection = LineEndSection, LineEndTop = LineEndTop,
            SectionId = sectionId,
            Name = name,
            Kind = Kind,
            Text = Text,
            Binding = Binding,
            SubreportName = SubreportName,
            SubreportXmlPath = SubreportXmlPath,
            SubreportTabText = SubreportTabText,
            LeftTwips = LeftTwips + ReportDesignerMetrics.PixelsToTwips(12),
            TopTwips = TopTwips + ReportDesignerMetrics.PixelsToTwips(12),
            WidthTwips = WidthTwips,
            HeightTwips = HeightTwips,
            FontFamily = FontFamily,
            FontSize = FontSize,
            Bold = Bold,
            Italic = Italic,
            Underline = Underline,
            TextColor = TextColor,
            BackgroundColor = BackgroundColor,
            HorizontalAlignment = HorizontalAlignment,
            TextRotation = TextRotation,
            IsSuppressed = IsSuppressed,
            CanGrow = CanGrow,
            InterpretHtml = InterpretHtml,
            InterpretRtf = InterpretRtf,
            MaxNumberOfLines = MaxNumberOfLines,
            SuppressIfDuplicate = SuppressIfDuplicate,
            SuppressEmbeddedFieldBlankLines = SuppressEmbeddedFieldBlankLines,
            FormatString = FormatString,
            NativeDateTimeFormat = NativeDateTimeFormat,
            NativeNumberFormat = NativeNumberFormat,
            NativeNumericFormat = NativeNumericFormat,
            UseCrystalScreenMetrics = UseCrystalScreenMetrics,
            NoPrinterLayout = NoPrinterLayout,
            LockFormat = LockFormat,
            LockSizePosition = LockSizePosition,
            IndentTwips = IndentTwips,
            Analysis = Analysis?.Clone(),
            ChartMarker = ChartMarker
        };
    }
}

public sealed class ReportDesignerHighlightRule
{
    public bool Enabled { get; set; }
    public string FieldName { get; set; } = "";
    public string Operator { get; set; } = "is equal to";
    public string Value { get; set; } = "";
    public string FontStyle { get; set; } = "Default";
    public string TextColor { get; set; } = "#000000";
    public string BackgroundColor { get; set; } = "transparent";
    public string BorderStyle { get; set; } = "Default border style";

    public ReportDesignerHighlightRule Clone() => new()
    {
        Enabled = Enabled,
        FieldName = FieldName,
        Operator = Operator,
        Value = Value,
        FontStyle = FontStyle,
        TextColor = TextColor,
        BackgroundColor = BackgroundColor,
        BorderStyle = BorderStyle
    };
}

public abstract class ReportDesignerSourceItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
}

public sealed class ReportDesignerField : ReportDesignerSourceItem
{
    public string Name { get; set; } = "";
    public string Table { get; set; } = "";
    public string LongName { get; set; } = "";
    /// <summary>Legacy field-binding value. Formula expression text lives in Expression.</summary>
    public string Formula { get; set; } = "";
    public string Expression { get; set; } = "";
    public string Syntax { get; set; } = "Crystal";
    public string Type { get; set; } = "";
    public bool IsFormula { get; set; }
    /// <summary>Crystal data source when it is not <c>{Table.Name}</c>: PrintDate, PageNumber, GroupName ({...}).</summary>
    public string CrystalBinding { get; set; } = "";
    public string DisplayName => string.IsNullOrWhiteSpace(Table) ? Name : $"{Table}.{Name}";
    public string Reference => CrystalBinding.Length > 0 ? CrystalBinding : IsFormula ? $"{{@{Name.TrimStart('@')}}}" : $"{{{DisplayName}}}";
}

public sealed class ReportDesignerDataTable : ReportDesignerSourceItem
{
    public string Name { get; set; } = "";
    public string Schema { get; set; } = "";
    /// <summary>Whether this catalog object is a view rather than a table.</summary>
    public bool IsView { get; set; }
    public string SourceName { get; set; } = "";
    public string CommandText { get; set; } = "";
    /// <summary>ADO.NET XML file this table was loaded from, written back as ConnectionInfo/@File_Path_.</summary>
    public string DataFile { get; set; } = "";
    public List<ReportDesignerField> Fields { get; set; } = new();
    public string DisplayName => string.IsNullOrWhiteSpace(Schema) ? Name : $"{Schema}.{Name}";
}

public sealed class ReportDesignerSummary : ReportDesignerSourceItem
{
    public ReportDesignerField Field { get; set; } = new();
    public string Operation { get; set; } = "Sum";
    public string GroupName { get; set; } = "";
}

public sealed class ReportDesignerSort : ReportDesignerSourceItem
{
    public ReportDesignerField Field { get; set; } = new();
    public string Direction { get; set; } = "Ascending";
    public string SortType { get; set; } = "RecordSortField";
}

public sealed class ReportDesignerFilter
{
    public ReportDesignerField Field { get; set; } = new();
    public string Operator { get; set; } = "is equal to";
    public string Value { get; set; } = "";
}

public sealed class ReportCreationWizardResult
{
    public string Title { get; set; } = "Untitled Report";
    public List<ReportDesignerDataTable> SelectedTables { get; set; } = new();
    public List<ReportDesignerField> DisplayFields { get; set; } = new();
    public List<ReportDesignerField> GroupFields { get; set; } = new();
    public List<ReportDesignerSummary> Summaries { get; set; } = new();
    public List<ReportDesignerFilter> Filters { get; set; } = new();
    public List<ReportDesignerDataLink> Links { get; set; } = new();
    public string CustomSql { get; set; } = "";
    public string TemplateName { get; set; } = "No Template";
}

public sealed class ReportDesignerParameter : ReportDesignerSourceItem
{
    public string Name { get; set; } = "";
    public string Prompt { get; set; } = "";
    public string Type { get; set; } = "";
    public bool Required { get; set; } = true;
    public bool AllowMultiple { get; set; }
    /// <summary>Crystal range-capable parameter (<c>DiscreteOrRangeKind</c> RangeValue or DiscreteAndRangeValue): its formula value is a range.</summary>
    public bool AllowRange { get; set; }
}

public sealed class ReportDesignerGroup : ReportDesignerSourceItem
{
    public string Name { get; set; } = "";
    public string Condition { get; set; } = "";
    public string SortDirection { get; set; } = "Ascending";
    /// <summary>Crystal hierarchical grouping: the field holding each record's parent instance ID; empty for an ordinary group.</summary>
    public string ParentIdField { get; set; } = "";
    public string InstanceIdField { get; set; } = "";
    /// <summary>Twips each hierarchy level indents this group's header, footer and inner sections.</summary>
    public int HierarchicalIndent { get; set; }
    public bool IsHierarchical => ParentIdField.Length > 0;
    /// <summary>Crystal group-name formula (Group Options "customize group name field"); empty when the condition value names the group.</summary>
    public string NameFormula { get; set; } = "";
    public string NameFormulaSyntax { get; set; } = "Crystal";
}

public sealed class ReportDesignerSubreport
{
    public string Name { get; set; } = "";
    public string FileName { get; set; } = "";
}

public sealed class ReportDesignerDataLink : ReportDesignerSourceItem
{
    public string LeftTable { get; set; } = "";
    public string LeftField { get; set; } = "";
    public string RightTable { get; set; } = "";
    public string RightField { get; set; } = "";
    public string JoinType { get; set; } = "Inner";
    public string Comparison { get; set; } = "=";
    /// <summary>Crystal Link Options. <c>NotEnforced</c> is the unchecked Enforce Join box.</summary>
    public string EnforceJoin { get; set; } = "NotEnforced";
    /// <summary>Crystal type applied to the link fields when Link Options sets one, such as <c>Xsd:longField</c>.</summary>
    public string FieldType { get; set; } = "";

    public string DisplayName => string.IsNullOrWhiteSpace(LeftTable) && string.IsNullOrWhiteSpace(RightTable)
        ? "New link"
        : $"{LeftTable}.{LeftField} {Comparison} {RightTable}.{RightField}";
}

public sealed class ReportDesignerElementSelection
{
    public ReportDesignerSection Section { get; set; } = default!;
    public ReportDesignerElement Element { get; set; } = default!;
    public IReadOnlyList<ReportDesignerElement>? Elements { get; set; }
}

public static class ReportDesignerMetrics
{
    public const int TwipsPerPixel = 15;

    public static int TwipsToPixels(int twips)
    {
        return twips <= 0 ? 0 : Math.Max(1, (int)Math.Round(twips / (double)TwipsPerPixel));
    }

    public static int PixelsToTwips(int pixels)
    {
        return Math.Max(0, pixels * TwipsPerPixel);
    }
}

/// <summary>
/// Parser and writer for the Crystal XML subset used by the FlexKit report designer.
/// </summary>
public static partial class ReportDesignerXmlSerializer
{
    private const string MetadataElementName = "FlexKitReportDesigner";

    public static ReportDesignerDocument FromFile(string xmlFilePath)
    {
        if (!File.Exists(xmlFilePath))
            throw new FileNotFoundException($"Report RDL not found: {xmlFilePath}", xmlFilePath);

        return FromXml(File.ReadAllText(xmlFilePath), Path.GetFileName(xmlFilePath), xmlFilePath);
    }

    /// <param name="areaOwnedSectionFlags">The designer opens a document for editing: show the report header's New Page Before, the
    /// report footer's New Page After and the page footer's Print at Bottom, which Crystal keeps on the area, on the section. The runtime
    /// loader leaves this off, so its pagination still reads those flags only from the area.</param>
    public static ReportDesignerDocument FromXml(string xml, string? sourceName = null, string? sourcePath = null, bool areaOwnedSectionFlags = false)
    {
        if (string.IsNullOrWhiteSpace(xml))
            throw new InvalidDataException("The report RDL is empty.");

        var sourceDocument = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        var root = sourceDocument.Root ?? throw new InvalidDataException("Invalid report RDL: missing root element.");
        var reportDefinition = Child(root, "ReportDefinition");
        if (root.Name != "Report" || reportDefinition is null || Child(reportDefinition, "Areas") is null)
            throw new InvalidDataException("Expected a Crystal Report containing ReportDefinition/Areas.");

        var document = new ReportDesignerDocument
        {
            SourceDocument = sourceDocument,
            SourceName = sourceName ?? Attribute(root, "Name") ?? "Report.xml",
            SourcePath = sourcePath ?? "",
            Title = GetReportTitle(root, sourceName),
            Comments = Attribute(Child(root, "Summaryinfo"), "ReportComments") ?? "",
            Author = Attribute(Child(root, "Summaryinfo"), "ReportAuthor") ?? "",
            ReportFilePath = Attribute(root, "FileName") ?? "",
            Created = FileTime(Attribute(Child(root, "Summaryinfo"), "FileCreated")),
            LastSaved = FileTime(Attribute(Child(root, "Summaryinfo"), "FileLastSaved")),
            Page = ParsePage(root)
        };

        ParseFields(root, document);
        ParseLinks(root, document);
        ParseCustomSql(root, document);
        ParseParameters(root, document);
        ParseGroups(root, document);
        ParseSorts(root, document);
        ParseSummaries(root, document);
        ParseRunningTotals(root, document);
        ParseFilters(root, document);
        ParseSubreports(root, document);

        if (reportDefinition != null)
            ParseSections(reportDefinition, document, areaOwnedSectionFlags);

        if (document.Sections.Count == 0)
            document.Sections.AddRange(ReportDesignerDocument.CreateBlank(document.Title).Sections);

        ReportDesignerEditing.AssignSectionGroups(document);

        document.StatusMessage = $"Loaded {document.Sections.Count} sections and {document.Elements.Count()} objects.";
        document.OriginalDesign = SnapshotDesign(document);
        return document;
    }

    public static string ToXml(ReportDesignerDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        return SerializePreservingSource(document).ToString(SaveOptions.None);
    }

    private static DateTime? FileTime(string? text)
        => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) ? time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time : null;

    private static XDocument BuildSourceDocument(ReportDesignerDocument document)
    {
        var root = new XElement("Report",
            new XAttribute("Name", string.IsNullOrWhiteSpace(document.Title) ? "Untitled Report" : document.Title),
            new XAttribute("HasSavedData", "False"));

        var summary = new XElement("Summaryinfo", new XAttribute("ReportTitle", document.Title ?? ""));
        if (document.Created is { } created) summary.SetAttributeValue("FileCreated", created.ToString("o", CultureInfo.InvariantCulture));
        if (document.LastSaved is { } saved) summary.SetAttributeValue("FileLastSaved", saved.ToString("o", CultureInfo.InvariantCulture));
        root.Add(summary);
        root.Add(NewReportOptions());
        root.Add(new XElement("PrintOptions",
            new XAttribute("PageContentHeight", document.Page.ContentHeightTwips),
            new XAttribute("PageContentWidth", document.Page.ContentWidthTwips),
            new XAttribute("PaperOrientation", document.Page.Orientation),
            new XAttribute("PaperSize", document.Page.PaperSize),
            document.Page.NoPrinter ? new XAttribute("FlexKitNoPrinter", "true") : null,
            new XElement("PageMargins",
                new XAttribute("bottomMargin", document.Page.MarginBottomTwips),
                new XAttribute("leftMargin", document.Page.MarginLeftTwips),
                new XAttribute("rightMargin", document.Page.MarginRightTwips),
                new XAttribute("topMargin", document.Page.MarginTopTwips))));

        root.Add(BuildDatabaseElement(document));
        root.Add(BuildDataDefinitionElement(document));

        var areas = new XElement("Areas");
        root.Add(new XElement("ReportDefinition", areas));

        var built = new XDocument(root);
        foreach (var section in document.Sections)
        {
            var area = areas.Elements("Area").FirstOrDefault(candidate =>
                Attribute(candidate, "Name") == section.AreaName && Attribute(candidate, "Kind") == section.Kind);
            if (area is null)
            {
                area = CreateAreaElement(section);
                areas.Add(area);
            }
            var sectionElement = CreateSectionElement(section);
            area.Element("Sections")!.Add(sectionElement);
            var objects = sectionElement.Element("ReportObjects")!;
            foreach (var element in section.Elements)
            {
                var objectElement = BuildObject(element);
                objects.Add(objectElement);
            }
        }

        return built;
    }

    private static XElement BuildDatabaseElement(ReportDesignerDocument document)
    {
        var tables = document.DataSources.Count > 0
            ? document.DataSources
            : document.Fields
                .Where(field => !string.IsNullOrWhiteSpace(field.Table))
                .GroupBy(field => field.Table)
                .Select(group => new ReportDesignerDataTable
                {
                    Name = group.Key,
                    Fields = group.Select(CloneField).ToList()
                })
                .ToList();

        return new XElement("Database", BuildTableLinksElement(document),
            new XElement("Tables", tables.Select(table =>
            {
                var node = BuildTable(table);
                node.Add(new XElement("Fields", table.Fields.Select(BuildDatabaseField)));
                return node;
            })));
    }

    private static XElement BuildTableLinksElement(ReportDesignerDocument document)
    {
        return new XElement("TableLinks",
            document.Links
                .Where(link =>
                    !string.IsNullOrWhiteSpace(link.LeftTable) &&
                    !string.IsNullOrWhiteSpace(link.LeftField) &&
                    !string.IsNullOrWhiteSpace(link.RightTable) &&
                    !string.IsNullOrWhiteSpace(link.RightField))
                .GroupBy(link => (link.LeftTable, link.RightTable, link.JoinType, link.Comparison))
                .Select(links =>
                    new XElement("TableLink",
                        new XAttribute("JoinType", ToCrystalJoinType(links.Key.JoinType)),
                        links.Key.Comparison == "=" ? null : new XAttribute("Comparison", links.Key.Comparison),
                        string.IsNullOrWhiteSpace(links.First().EnforceJoin) ? null : new XAttribute("EnforceJoin", links.First().EnforceJoin),
                        new XElement("SourceFields", links.Select(link => BuildLinkField(document, link.LeftTable, link.LeftField, link.FieldType))),
                        new XElement("DestinationFields", links.Select(link => BuildLinkField(document, link.RightTable, link.RightField, link.FieldType))))));
    }

    private static XElement BuildLinkField(ReportDesignerDocument document, string table, string field, string? linkType)
    {
        var stored = document.Fields.Concat(document.DataSources.SelectMany(source => source.Fields))
            .FirstOrDefault(item => item.Table.Equals(table, StringComparison.OrdinalIgnoreCase) && item.Name.Equals(field, StringComparison.OrdinalIgnoreCase))?.Type;
        var type = NormalizeCrystalType(string.IsNullOrWhiteSpace(linkType) ? stored : linkType);
        if (type.Length == 0) type = "Xsd:stringField";
        var bytes = type.Contains("long", StringComparison.OrdinalIgnoreCase) || type.Contains("decimal", StringComparison.OrdinalIgnoreCase)
            || type.Contains("date", StringComparison.OrdinalIgnoreCase) ? 8
            : type.Contains("string", StringComparison.OrdinalIgnoreCase) ? 131070 : 0;
        return new XElement("Field",
            new XAttribute("FormulaName", $"{{{table}.{field}}}"),
            new XAttribute("Kind", "DatabaseField"),
            new XAttribute("Name", field),
            new XAttribute("NumberOfBytes", bytes),
            new XAttribute("ValueType", type));
    }

    private static XElement BuildDataDefinitionElement(ReportDesignerDocument document)
    {
        return new XElement("DataDefinition",
            new XElement("Groups", document.Groups.Select(BuildGroup)),
            new XElement("RecordSelectionFormula", BuildSelectionFormula(document)),
            new XElement("SortFields", document.Sorts.Select(BuildSort)),
            new XElement("SummaryFields", document.Summaries.Select(BuildSummary)),
            new XElement("RunningTotalFieldDefinitions", document.RunningTotals.Select(BuildRunningTotal)),
            new XElement("FormulaFieldDefinitions", document.Fields.Where(field => field.IsFormula).Select(BuildFormula)),
            new XElement("ParameterFieldDefinitions", document.Parameters.Select(BuildParameter)));
    }

    private static ReportDesignerField CloneField(ReportDesignerField field)
    {
        return new ReportDesignerField
        {
            Id = field.Id,
            Name = field.Name,
            Table = field.Table,
            LongName = field.LongName,
            Formula = field.Formula,
            Expression = field.Expression,
            Syntax = field.Syntax,
            Type = field.Type,
            IsFormula = field.IsFormula,
            CrystalBinding = field.CrystalBinding
        };
    }

    private static void ApplyPrintOptions(XElement root, ReportDesignerPage page)
    {
        var printOptions = Child(root, "PrintOptions") ?? EnsureChild(root, "PrintOptions");
        printOptions.SetAttributeValue("PageContentHeight", page.ContentHeightTwips);
        printOptions.SetAttributeValue("PageContentWidth", page.ContentWidthTwips);
        printOptions.SetAttributeValue("PaperOrientation", page.Orientation);
        printOptions.SetAttributeValue("PaperSize", page.PaperSize);
        printOptions.SetAttributeValue("FlexKitNoPrinter", page.NoPrinter ? "true" : null);

        var margins = Child(printOptions, "PageMargins") ?? EnsureChild(printOptions, "PageMargins");
        margins.SetAttributeValue("bottomMargin", page.MarginBottomTwips);
        margins.SetAttributeValue("leftMargin", page.MarginLeftTwips);
        margins.SetAttributeValue("rightMargin", page.MarginRightTwips);
        margins.SetAttributeValue("topMargin", page.MarginTopTwips);
    }

    private static void ApplyElement(ReportDesignerElement element, XElement objectElement)
    {
        objectElement.Element("FlexKitAnalysis")?.Remove();
        if (element.Analysis is not null) objectElement.Add(element.Analysis.ToXml());
        objectElement.Element("FlexKitChartMarker")?.Remove();
        if (element.ChartMarker is not null) objectElement.Add(element.ChartMarker.ToXml());
        ReportObjectVisual.Write(element.Visual, objectElement);
        objectElement.SetAttributeValue("Name", string.IsNullOrWhiteSpace(element.Name) ? element.Kind : element.Name);
        objectElement.SetAttributeValue("Kind", string.IsNullOrWhiteSpace(element.Kind) ? InferKindFromObjectElement(objectElement) : element.Kind);
        objectElement.SetAttributeValue("Top", element.TopTwips);
        objectElement.SetAttributeValue("Left", element.LeftTwips);
        objectElement.SetAttributeValue("Width", element.WidthTwips);
        objectElement.SetAttributeValue("Height", element.HeightTwips);

        if (element.Kind == "Field") objectElement.SetAttributeValue("TextInterpretation", element.InterpretRtf ? "Rtf" : element.InterpretHtml ? "Html" : null);
        if (element.MaxNumberOfLines < 0)
            throw new InvalidDataException("MaxNumberOfLines must be a non-negative integer; zero means unlimited.");
        if (objectElement.Name.LocalName is "FieldObject" or "TextObject" or "FieldHeadingObject")
            objectElement.SetAttributeValue("MaxNumberOfLines", element.MaxNumberOfLines);
        if (objectElement.Name.LocalName == "FieldObject")
            objectElement.SetAttributeValue("SuppressIfDuplicate", element.SuppressIfDuplicate);
        if (objectElement.Name.LocalName is "TextObject" or "FieldHeadingObject")
            objectElement.SetAttributeValue("SuppressEmbeddedFieldBlankLines", element.SuppressEmbeddedFieldBlankLines);

        var kind = element.Kind.Trim();
        if (string.Equals(kind, "Text", StringComparison.OrdinalIgnoreCase))
        {
            (Child(objectElement, "Text") ?? EnsureChild(objectElement, "Text")).Value = element.Text ?? "";
        }
        else if (string.Equals(kind, "FieldHeading", StringComparison.OrdinalIgnoreCase))
        {
            objectElement.SetAttributeValue("FieldObjectName", element.Binding ?? "");
            (Child(objectElement, "Text") ?? EnsureChild(objectElement, "Text")).Value = element.Text ?? "";
        }
        else if (string.Equals(kind, "Subreport", StringComparison.OrdinalIgnoreCase))
        {
            objectElement.SetAttributeValue("SubreportName", element.SubreportName ?? "");
            if (!string.IsNullOrWhiteSpace(element.SubreportXmlPath))
                objectElement.SetAttributeValue("SubreportXmlPath", element.SubreportXmlPath);
        }
        else
        {
            objectElement.SetAttributeValue("DataSource", element.Binding ?? "");
        }

        var color = Child(objectElement, "Color") ?? EnsureChild(objectElement, "Color");
        SetColorElement(color, element.TextColor, alphaWhenTransparent: 255);

        var font = Child(objectElement, "Font") ?? EnsureChild(objectElement, "Font");
        font.SetAttributeValue("Bold", Lower(element.Bold));
        font.SetAttributeValue("FontFamily", string.IsNullOrWhiteSpace(element.FontFamily) ? "Arial" : element.FontFamily);
        font.SetAttributeValue("Italic", Lower(element.Italic));
        font.SetAttributeValue("Name", string.IsNullOrWhiteSpace(element.FontFamily) ? "Arial" : element.FontFamily);
        font.SetAttributeValue("OriginalFontName", string.IsNullOrWhiteSpace(element.FontFamily) ? "Arial" : element.FontFamily);
        font.SetAttributeValue("Size", element.FontSize.ToString("0.##", CultureInfo.InvariantCulture));
        font.SetAttributeValue("SizeinPoints", element.FontSize.ToString("0.##", CultureInfo.InvariantCulture));
        font.SetAttributeValue("Style", element.Bold ? "Bold" : element.Underline ? "Underline" : "Regular");
        font.SetAttributeValue("Underline", Lower(element.Underline));
        font.SetAttributeValue("Unit", "Point");

        var objectFormat = Child(objectElement, "ObjectFormat") ?? EnsureChild(objectElement, "ObjectFormat");
        objectFormat.SetAttributeValue("EnableCanGrow", Lower(element.CanGrow));
        objectFormat.SetAttributeValue("EnableCloseAtPageBreak", Lower(element.Visual.CloseAtPageBreak));
        objectFormat.SetAttributeValue("EnableSuppress", Lower(element.IsSuppressed));
        objectFormat.SetAttributeValue("TextRotation", element.TextRotation == 0 ? null : element.TextRotation);
        objectFormat.SetAttributeValue("HorizontalAlignment", string.IsNullOrWhiteSpace(element.HorizontalAlignment) ? "Default" : element.HorizontalAlignment);
        objectFormat.SetAttributeValue("FlexKitFormatString", element.FormatString ?? "");
        objectFormat.SetAttributeValue("FlexKitCrystalScreenMetrics", Lower(element.UseCrystalScreenMetrics));
        objectElement.Elements("FlexKitNativeDateTimeFormat").Remove();
        if (element.NativeDateTimeFormat is { } nativeDateTime) objectElement.Add(nativeDateTime.ToXml());
        objectElement.Elements("FlexKitNativeNumberFormat").Remove();
        if (element.NativeNumberFormat is { } nativeNumber) objectElement.Add(nativeNumber.ToXml());
        objectElement.Elements("FlexKitNativeNumericFormat").Remove();
        if (element.NativeNumericFormat is { } nativeNumeric) objectElement.Add(nativeNumeric.ToXml());
        objectFormat.SetAttributeValue("FlexKitLockFormat", Lower(element.LockFormat));
        objectFormat.SetAttributeValue("FlexKitLockSizePosition", Lower(element.LockSizePosition));
        objectFormat.SetAttributeValue("FlexKitIndentTwips", element.IndentTwips);

        var border = Child(objectElement, "Border") ?? EnsureChild(objectElement, "Border");
        var background = Child(border, "BackgroundColor") ?? EnsureChild(border, "BackgroundColor");
        SetColorElement(background, element.BackgroundColor, alphaWhenTransparent: 0);

        objectElement.Elements("FlexKitHighlightRule").Remove();
        if (element.HighlightRule.Enabled)
        {
            objectElement.Add(new XElement("FlexKitHighlightRule",
                new XAttribute("Enabled", Lower(element.HighlightRule.Enabled)),
                new XAttribute("FieldName", element.HighlightRule.FieldName ?? ""),
                new XAttribute("Operator", element.HighlightRule.Operator ?? ""),
                new XAttribute("Value", element.HighlightRule.Value ?? ""),
                new XAttribute("FontStyle", element.HighlightRule.FontStyle ?? ""),
                new XAttribute("TextColor", element.HighlightRule.TextColor ?? ""),
                new XAttribute("BackgroundColor", element.HighlightRule.BackgroundColor ?? ""),
                new XAttribute("BorderStyle", element.HighlightRule.BorderStyle ?? "")));
        }
    }

    // Crystal keeps the report header's New Page Before, the report footer's New Page After, and the page footer's
    // Print at Bottom and New Page After on the area. Page Header and Page Footer also keep Keep Together on the area.
    private static bool AreaOwnsNewPageBefore(ReportDesignerSection section) => section.Kind == "ReportHeader";
    private static bool AreaOwnsNewPageAfter(ReportDesignerSection section) => section.Kind is "ReportFooter" or "PageFooter";
    private static bool AreaOwnsPrintAtBottom(ReportDesignerSection section) => section.Kind == "PageFooter";
    private static bool AreaKeepTogether(ReportDesignerSection section) => section.Kind is "PageHeader" or "PageFooter" && section.KeepTogether;

    private static XElement CreateAreaElement(ReportDesignerSection section)
    {
        return new XElement("Area",
            new XAttribute("Kind", section.Kind),
            new XAttribute("Name", string.IsNullOrWhiteSpace(section.AreaName) ? $"{section.Kind}Area" : section.AreaName),
            new XElement("AreaFormat",
                new XAttribute("EnableKeepTogether", Lower(AreaKeepTogether(section))),
                new XAttribute("EnableNewPageAfter", Lower(AreaOwnsNewPageAfter(section) && section.NewPageAfter)),
                new XAttribute("EnableNewPageBefore", Lower(AreaOwnsNewPageBefore(section) && section.NewPageBefore)),
                new XAttribute("EnablePrintAtBottomOfPage", Lower(AreaOwnsPrintAtBottom(section) && section.PrintAtBottomOfPage)),
                new XAttribute("EnableResetPageNumberAfter", "false"),
                new XAttribute("EnableSuppress", "false"),
                new XAttribute("EnableHideForDrillDown", "false")),
            new XElement("Sections"));
    }

    private static XElement CreateSectionElement(ReportDesignerSection section)
    {
        return new XElement("Section",
            new XAttribute("Height", section.HeightTwips),
            new XAttribute("Kind", section.Kind),
            new XAttribute("Name", section.Name),
            new XElement("SectionFormat",
                new XAttribute("CssClass", ""),
                new XAttribute("EnableKeepTogether", Lower(section.KeepTogether)),
                new XAttribute("EnableHideForDrillDown", Lower(section.HideForDrillDown)),
                new XAttribute("EnableNewPageAfter", Lower(!AreaOwnsNewPageAfter(section) && section.NewPageAfter)),
                new XAttribute("EnableNewPageBefore", Lower(!AreaOwnsNewPageBefore(section) && section.NewPageBefore)),
                new XAttribute("EnablePrintAtBottomOfPage", Lower(!AreaOwnsPrintAtBottom(section) && section.PrintAtBottomOfPage)),
                new XAttribute("EnableResetPageNumberAfter", Lower(section.ResetPageNumberAfter)),
                new XAttribute("EnableSuppress", Lower(section.IsSuppressed)),
                new XAttribute("EnableSuppressIfBlank", Lower(section.SuppressIfBlank)),
                new XAttribute("EnableUnderlaySection", Lower(section.UnderlayFollowingSections)),
                new XAttribute("ReadOnly", Lower(section.ReadOnly)),
                new XAttribute("RelativePositions", Lower(section.RelativePositions)),
                new XElement("SectionAreaConditionFormulas",
                    string.IsNullOrWhiteSpace(section.SuppressFormula) ? null : new XAttribute("EnableSuppress", section.SuppressFormula)),
                CreateColorElement("BackgroundColor", section.BackgroundColor, 0)),
            new XElement("ReportObjects"));
    }

    private static XElement CreateObjectElement(ReportDesignerElement element)
    {
        var tag = element.Kind switch
        {
            var kind when string.Equals(kind, "Text", StringComparison.OrdinalIgnoreCase) => "TextObject",
            var kind when string.Equals(kind, "FieldHeading", StringComparison.OrdinalIgnoreCase) => "FieldHeadingObject",
            var kind when string.Equals(kind, "Subreport", StringComparison.OrdinalIgnoreCase) => "SubreportObject",
            var kind when string.Equals(kind, "Box", StringComparison.OrdinalIgnoreCase) => "BoxObject",
            var kind when string.Equals(kind, "Line", StringComparison.OrdinalIgnoreCase) => "LineObject",
            var kind when string.Equals(kind, "Picture", StringComparison.OrdinalIgnoreCase) => "PictureObject",
            "Map" => "MapObject",
            "Chart" => "ChartObject",
            "CrossTab" => "CrossTabObject",
            "Table" => "TableObject",
            _ => "FieldObject"
        };

        var objectElement = new XElement(tag,
            new XAttribute("Name", string.IsNullOrWhiteSpace(element.Name) ? element.Kind : element.Name),
            new XAttribute("Kind", string.IsNullOrWhiteSpace(element.Kind) ? "Field" : element.Kind),
            new XAttribute("Top", element.TopTwips),
            new XAttribute("Left", element.LeftTwips),
            new XAttribute("Width", element.WidthTwips),
            new XAttribute("Height", element.HeightTwips));

        if (tag == "TextObject" || tag == "FieldHeadingObject")
            objectElement.Add(new XElement("Text", element.Text ?? ""));
        else if (tag == "SubreportObject")
            objectElement.SetAttributeValue("SubreportName", element.SubreportName ?? "");
        else
            objectElement.SetAttributeValue("DataSource", element.Binding ?? "");

        objectElement.Add(CreateColorElement("Color", element.TextColor, 255));
        objectElement.Add(new XElement("Font",
            new XAttribute("Bold", Lower(element.Bold)),
            new XAttribute("FontFamily", string.IsNullOrWhiteSpace(element.FontFamily) ? "Arial" : element.FontFamily),
            new XAttribute("Italic", Lower(element.Italic)),
            new XAttribute("Name", string.IsNullOrWhiteSpace(element.FontFamily) ? "Arial" : element.FontFamily),
            new XAttribute("OriginalFontName", string.IsNullOrWhiteSpace(element.FontFamily) ? "Arial" : element.FontFamily),
            new XAttribute("Size", element.FontSize.ToString("0.##", CultureInfo.InvariantCulture)),
            new XAttribute("SizeinPoints", element.FontSize.ToString("0.##", CultureInfo.InvariantCulture)),
            new XAttribute("Style", element.Bold ? "Bold" : element.Underline ? "Underline" : "Regular"),
            new XAttribute("Underline", Lower(element.Underline)),
            new XAttribute("Unit", "Point")));
        objectElement.Add(new XElement("ObjectFormat",
            new XAttribute("EnableCanGrow", Lower(element.CanGrow)),
            new XAttribute("EnableCloseAtPageBreak", "true"),
            new XAttribute("EnableKeepTogether", Lower(!string.Equals(element.Kind, "CrossTab", StringComparison.OrdinalIgnoreCase))),
            new XAttribute("EnableSuppress", Lower(element.IsSuppressed)),
            element.TextRotation == 0 ? null : new XAttribute("TextRotation", element.TextRotation),
            new XAttribute("HorizontalAlignment", string.IsNullOrWhiteSpace(element.HorizontalAlignment) ? "Default" : element.HorizontalAlignment)));
        objectElement.Add(new XElement("ObjectFormatConditionFormulas"));
        return objectElement;
    }

    private static void ParseSections(XElement reportDefinition, ReportDesignerDocument document, bool areaOwnedSectionFlags = false)
    {
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var area in Child(reportDefinition, "Areas")?.Elements("Area") ?? Enumerable.Empty<XElement>())
        {
            var areaName = Attribute(area, "Name") ?? "";
            var areaId = Guid.NewGuid().ToString("N");
            var areaFormat = Child(area, "AreaFormat");
            var sectionElements = (Child(area, "Sections")?.Elements("Section") ?? Enumerable.Empty<XElement>()).ToList();
            for (var index = 0; index < sectionElements.Count; index++)
            {
                var sectionElement = sectionElements[index];
                var sectionName = Attribute(sectionElement, "Name") ?? "Section";
                var sectionId = MakeUniqueId(sectionName, usedIds);
                var format = Child(sectionElement, "SectionFormat");
                var section = new ReportDesignerSection
                {
                    Id = sectionId,
                    SourceKey = sectionId,
                    Name = sectionName,
                    Kind = Attribute(sectionElement, "Kind") ?? Attribute(area, "Kind") ?? "Detail",
                    AreaName = areaName,
                    AreaId = areaId,
                    HeightTwips = ParseInt(Attribute(sectionElement, "Height"), 360),
                    HideForDrillDown = ParseBool(Attribute(format, "EnableHideForDrillDown")),
                    IsSuppressed = ParseBool(Attribute(format, "EnableSuppress")),
                    SuppressFormula = Attribute(Child(format, "SectionAreaConditionFormulas"), "EnableSuppress") ?? "",
                    PrintAtBottomOfPage = ParseBool(Attribute(format, "EnablePrintAtBottomOfPage")),
                    SuppressIfBlank = ParseBool(Attribute(format, "EnableSuppressIfBlank")),
                    UnderlayFollowingSections = ParseBool(Attribute(format, "EnableUnderlaySection")),
                    ReadOnly = ParseBool(Attribute(format, "ReadOnly")),
                    RelativePositions = ParseBool(Attribute(format, "RelativePositions")),
                    NewPageBefore = ParseBool(Attribute(format, "EnableNewPageBefore")),
                    NewPageAfter = ParseBool(Attribute(format, "EnableNewPageAfter")),
                    ResetPageNumberAfter = ParseBool(Attribute(format, "EnableResetPageNumberAfter")),
                    KeepTogether = ParseBool(Attribute(format, "EnableKeepTogether"), true),
                    BackgroundColor = ColorFromElement(Child(format, "BackgroundColor"), "#ffffff")
                };
                // Crystal stores the report header's New Page Before, the report footer's New Page After,
                // and the page footer's Print at Bottom on the area. The section expert edits one set of flags.
                if (areaOwnedSectionFlags)
                {
                    if (index == 0 && ParseBool(Attribute(areaFormat, "EnableNewPageBefore"))) section.NewPageBefore = true;
                    if (index == sectionElements.Count - 1 && ParseBool(Attribute(areaFormat, "EnableNewPageAfter"))) section.NewPageAfter = true;
                    if (ParseBool(Attribute(areaFormat, "EnablePrintAtBottomOfPage"))) section.PrintAtBottomOfPage = true;
                }

                document.SourceSections[section.SourceKey] = sectionElement;
                ParseObjects(sectionElement, section, document);
                document.Sections.Add(section);
            }
        }
    }

    private static void ParseObjects(XElement sectionElement, ReportDesignerSection section, ReportDesignerDocument document)
    {
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var objectElement in Child(sectionElement, "ReportObjects")?.Elements() ?? Enumerable.Empty<XElement>())
        {
            if (!objectElement.Name.LocalName.EndsWith("Object", StringComparison.OrdinalIgnoreCase))
                continue;

            var objectName = Attribute(objectElement, "Name") ?? objectElement.Name.LocalName;
            var id = MakeUniqueId($"{section.Id}-{(string.IsNullOrWhiteSpace(objectName) ? objectElement.Name.LocalName : objectName)}", usedIds);
            var kind = InferKindFromObjectElement(objectElement);
            var objectFormat = Child(objectElement, "ObjectFormat");
            var font = Child(objectElement, "Font");
            var element = new ReportDesignerElement
            {
                Id = id,
                SourceKey = id,
                SectionId = section.Id,
                Name = objectName,
                Kind = kind,
                Text = Child(objectElement, "Text")?.Value ?? "",
                Binding = Attribute(objectElement, "DataSource") ?? Attribute(objectElement, "FieldObjectName") ?? "",
                SubreportName = Attribute(objectElement, "SubreportName") ?? "",
                SubreportXmlPath = Attribute(objectElement, "SubreportXmlPath") ?? "",
                LeftTwips = ParseInt(Attribute(objectElement, "Left")),
                TopTwips = ParseInt(Attribute(objectElement, "Top")),
                WidthTwips = ParseInt(Attribute(objectElement, "Width"), 1440),
                LineEndSection = Attribute(objectElement, "LineEndSection") ?? "",
                LineEndTop = ParseInt(Attribute(objectElement, "LineEndTop")),
                HeightTwips = ParseInt(Attribute(objectElement, "Height"), 240),
                FontFamily = Attribute(font, "FontFamily") ?? Attribute(font, "Name") ?? "Arial",
                FontSize = ParseDecimal(Attribute(font, "SizeinPoints") ?? Attribute(font, "Size"), 10m),
                Bold = ParseBool(Attribute(font, "Bold")),
                Italic = ParseBool(Attribute(font, "Italic")),
                Underline = ParseBool(Attribute(font, "Underline")),
                TextColor = ColorFromElement(Child(objectElement, "Color"), "#000000"),
                BackgroundColor = ColorFromElement(Child(Child(objectElement, "Border"), "BackgroundColor"), "transparent"),
                HorizontalAlignment = Attribute(objectFormat, "HorizontalAlignment") ?? "Default",
                TextRotation = ParseInt(Attribute(objectFormat, "TextRotation")),
                IsSuppressed = ParseBool(Attribute(objectFormat, "EnableSuppress")),
                CanGrow = ParseBool(Attribute(objectFormat, "EnableCanGrow")),
                InterpretHtml = Attribute(objectElement, "TextInterpretation") == "Html",
                InterpretRtf = Attribute(objectElement, "TextInterpretation") == "Rtf",
                MaxNumberOfLines = ParseMaxNumberOfLines(Attribute(objectElement, "MaxNumberOfLines")),
                SuppressIfDuplicate = ParseBool(Attribute(objectElement, "SuppressIfDuplicate")),
                SuppressEmbeddedFieldBlankLines = ParseBool(Attribute(objectElement, "SuppressEmbeddedFieldBlankLines")),
                FormatString = Attribute(objectFormat, "FlexKitFormatString") ?? "",
                NativeDateTimeFormat = ReportNativeDateTimeFormat.Read(objectElement),
                NativeNumberFormat = ReportNativeNumberFormat.Read(objectElement),
                NativeNumericFormat = ReportNativeNumericFormat.Read(objectElement),
                UseCrystalScreenMetrics = ParseBool(Attribute(objectFormat, "FlexKitCrystalScreenMetrics"),
                    document.SourceDocument?.Root?.Attribute(NativeCrystal.CrystalReportXmlVersion.Attribute) is not null),
                NoPrinterLayout = document.Page.NoPrinter,
                LockFormat = ParseBool(Attribute(objectFormat, "FlexKitLockFormat")),
                LockSizePosition = ParseBool(Attribute(objectFormat, "FlexKitLockSizePosition")),
                IndentTwips = ParseInt(Attribute(objectFormat, "FlexKitIndentTwips")),
                HighlightRule = ParseHighlightRule(Child(objectElement, "FlexKitHighlightRule"))
            };

            if (string.Equals(kind, "Subreport", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(element.Text))
                element.Text = string.IsNullOrWhiteSpace(element.SubreportName) ? "Subreport" : element.SubreportName;

            element.Visual = ReportObjectVisual.Read(objectElement);
            element.Analysis = ReportAnalysisDefinition.Read(objectElement);
            element.ChartMarker = ReportChartMarker.Read(objectElement);
            document.SourceObjects[element.SourceKey] = objectElement;
            section.Elements.Add(element);
        }
    }

    private static void ParseFields(XElement root, ReportDesignerDocument document)
    {
        foreach (var table in Child(Child(root, "Database"), "Tables")?.Elements("Table") ?? Enumerable.Empty<XElement>())
        {
            var tableName = Attribute(table, "Alias") ?? Attribute(table, "Name") ?? "";
            var dataTable = new ReportDesignerDataTable
            {
                Name = tableName,
                Schema = ParseSchemaName(Attribute(table, "QualifiedName")),
                SourceName = Attribute(table, "Name") ?? tableName,
                CommandText = Child(table, "Command")?.Value ?? "",
                DataFile = Attribute(Child(table, "ConnectionInfo"), "File_Path_") ?? ""
            };
            document.SourceItems[dataTable.Id] = table;

            foreach (var field in Child(table, "Fields")?.Elements("Field") ?? Enumerable.Empty<XElement>())
            {
                var designerField = new ReportDesignerField
                {
                    Name = Attribute(field, "Name") ?? Attribute(field, "ShortName") ?? "",
                    Table = tableName,
                    LongName = Attribute(field, "LongName") ?? "",
                    Formula = Attribute(field, "FormulaForm") ?? Attribute(field, "FormulaName") ?? "",
                    Type = Attribute(field, "Type") ?? Attribute(field, "ValueType") ?? ""
                };
                document.Fields.Add(designerField);
                dataTable.Fields.Add(CloneField(designerField));
                document.SourceItems[designerField.Id] = field;
            }

            if (!string.IsNullOrWhiteSpace(dataTable.Name))
                document.DataSources.Add(dataTable);
        }

        foreach (var formula in Child(Child(root, "DataDefinition"), "FormulaFieldDefinitions")?.Elements("FormulaFieldDefinition") ?? Enumerable.Empty<XElement>())
        {
            var name = (Attribute(formula, "Name") ?? Attribute(formula, "FormulaName") ?? "Formula").Trim('{', '}').TrimStart('@');
            var designerField = new ReportDesignerField
            {
                Name = name.TrimStart('@'),
                Formula = Attribute(formula, "FormulaName") ?? $"{{@{name.TrimStart('@')}}}",
                Expression = formula.Value,
                Syntax = Attribute(formula, "Syntax") ?? "Crystal",
                Type = Attribute(formula, "ValueType") ?? "Formula",
                IsFormula = true
            };
            document.Fields.Add(designerField);
            document.SourceItems[designerField.Id] = formula;
        }
    }

    private static void ParseLinks(XElement root, ReportDesignerDocument document)
    {
        foreach (var tableLink in Child(Child(root, "Database"), "TableLinks")?.Elements("TableLink") ?? Enumerable.Empty<XElement>())
        {
            var sourceFields = ParseLinkFields(Child(tableLink, "SourceFields"));
            var destinationFields = ParseLinkFields(Child(tableLink, "DestinationFields"));
            var count = Math.Min(sourceFields.Count, destinationFields.Count);
            for (var index = 0; index < count; index++)
            {
                var source = sourceFields[index];
                var destination = destinationFields[index];
                var link = new ReportDesignerDataLink
                {
                    LeftTable = source.Table,
                    LeftField = source.Field,
                    RightTable = destination.Table,
                    RightField = destination.Field,
                    Comparison = CrystalXmlReportLoader.ReadLinkComparison(Attribute(tableLink, "Comparison")),
                    JoinType = FromCrystalJoinType(Attribute(tableLink, "JoinType")),
                    EnforceJoin = Attribute(tableLink, "EnforceJoin") ?? "NotEnforced",
                    FieldType = NormalizeCrystalType(source.Type.Length > 0 ? source.Type : destination.Type)
                };
                document.Links.Add(link);
                document.SourceItems[link.Id] = tableLink;
            }
        }

        foreach (var link in Child(root, MetadataElementName)?.Element("Links")?.Elements("Link") ?? Enumerable.Empty<XElement>())
        {
            var designerLink = new ReportDesignerDataLink
            {
                LeftTable = Attribute(link, "LeftTable") ?? "",
                LeftField = Attribute(link, "LeftField") ?? "",
                RightTable = Attribute(link, "RightTable") ?? "",
                RightField = Attribute(link, "RightField") ?? "",
                Comparison = CrystalXmlReportLoader.ReadLinkComparison(Attribute(link, "Comparison")),
                JoinType = Attribute(link, "JoinType") ?? "Inner"
            };

            if (!document.Links.Any(existing => SameLink(existing, designerLink)))
                document.Links.Add(designerLink);
        }
    }

    private static List<(string Table, string Field, string Type)> ParseLinkFields(XElement? container)
    {
        var fields = new List<(string Table, string Field, string Type)>();
        foreach (var fieldElement in container?.Elements("Field") ?? Enumerable.Empty<XElement>())
        {
            var formulaName = Attribute(fieldElement, "FormulaName") ?? "";
            var parsed = ParseCrystalFieldReference(formulaName);
            if (parsed.HasValue)
                fields.Add((parsed.Value.Table, parsed.Value.Field, NormalizeCrystalType(Attribute(fieldElement, "ValueType") ?? Attribute(fieldElement, "Type"))));
        }

        return fields;
    }

    private static void ParseCustomSql(XElement root, ReportDesignerDocument document)
    {
        var metadata = Child(root, MetadataElementName);
        document.CustomSql = Attribute(metadata?.Element("Sql"), "Query") ?? "";
        foreach (var field in metadata?.Element("Sql")?.Element("ResultFields")?.Elements("Field") ?? [])
            document.Fields.Add(new ReportDesignerField
            {
                Name = (string?)field.Attribute("Name") ?? "",
                LongName = (string?)field.Attribute("Name") ?? "",
                Type = (string?)field.Attribute("Type") ?? "String"
            });
    }

    private static (string Table, string Field)? ParseCrystalFieldReference(string formulaName)
    {
        if (string.IsNullOrWhiteSpace(formulaName))
            return null;

        var match = Regex.Match(formulaName.Trim(), @"^\{([^.}]+)\.([^}]+)\}$");
        if (!match.Success)
            return null;

        return (match.Groups[1].Value.Trim(), match.Groups[2].Value.Trim());
    }

    private static bool SameLink(ReportDesignerDataLink left, ReportDesignerDataLink right)
    {
        return string.Equals(left.LeftTable, right.LeftTable, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.LeftField, right.LeftField, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.RightTable, right.RightTable, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.RightField, right.RightField, StringComparison.OrdinalIgnoreCase) &&
               left.Comparison == right.Comparison &&
               string.Equals(left.JoinType, right.JoinType, StringComparison.OrdinalIgnoreCase);
    }

    private static string ParseSchemaName(string? qualifiedName)
    {
        if (string.IsNullOrWhiteSpace(qualifiedName))
            return "";

        var parts = qualifiedName.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 1 ? parts[^2] : "";
    }

    private static void ParseParameters(XElement root, ReportDesignerDocument document)
    {
        foreach (var parameter in Child(Child(root, "DataDefinition"), "ParameterFieldDefinitions")?.Elements("ParameterFieldDefinition") ?? Enumerable.Empty<XElement>())
        {
            var designerParameter = new ReportDesignerParameter
            {
                Name = Attribute(parameter, "Name") ?? "",
                Prompt = Attribute(parameter, "PromptText") ?? Attribute(parameter, "Prompt") ?? "",
                Type = Attribute(parameter, "ParameterValueKind") ?? Attribute(parameter, "ValueType") ?? "",
                Required = !ParseBool(Attribute(parameter, "IsOptionalPrompt") ?? Attribute(parameter, "OptionalPrompt")),
                AllowMultiple = ParseBool(Attribute(parameter, "EnableAllowMultipleValue")) || ParseBool(Attribute(parameter, "AllowMultipleValue")),
                AllowRange = Attribute(parameter, "DiscreteOrRangeKind") is "RangeValue" or "DiscreteAndRangeValue"
            };
            document.Parameters.Add(designerParameter);
            document.SourceItems[designerParameter.Id] = parameter;
        }
    }

    private static void ParseGroups(XElement root, ReportDesignerDocument document)
    {
        foreach (var group in Child(Child(root, "DataDefinition"), "Groups")?.Elements("Group") ?? Enumerable.Empty<XElement>())
        {
            var condition = Attribute(group, "ConditionField") ?? Attribute(group, "ConditionFormula") ?? Attribute(group, "GroupCondition") ?? Attribute(group, "FormulaName") ?? "";
            if (string.IsNullOrWhiteSpace(condition))
                condition = group.Descendants("Field").Select(field => Attribute(field, "FormulaName")).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

            var designerGroup = new ReportDesignerGroup
            {
                Name = Attribute(group, "Name") ?? condition,
                Condition = condition,
                SortDirection = Attribute(group, "SortDirection") ?? Attribute(group, "ConditionSortDirection") ??
                    (string?)root.Element("DataDefinition")?.Element("SortFields")?.Elements("SortField")
                        .FirstOrDefault(s => (string?)s.Attribute("SortType") == "GroupSortField" && (string?)s.Attribute("Field") == condition)?.Attribute("SortDirection") ?? "Ascending"
            };
            designerGroup.NameFormula = Attribute(group, "GroupNameFormula") ?? "";
            designerGroup.NameFormulaSyntax = Attribute(group, "GroupNameFormulaSyntax") ?? "Crystal";
            if (ParseBool(Attribute(group, "GroupHierarchically")))
            {
                designerGroup.ParentIdField = Attribute(group, "ParentIDField") ?? "";
                designerGroup.InstanceIdField = Attribute(group, "InstanceIDField") ?? condition;
                designerGroup.HierarchicalIndent = int.TryParse(Attribute(group, "HierarchicalIndent"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var indent) ? Math.Max(0, indent) : 0;
                if (designerGroup.ParentIdField.Length == 0) throw new InvalidDataException($"Hierarchical group {condition} has no parent ID field.");
            }
            document.Groups.Add(designerGroup);
            document.SourceItems[designerGroup.Id] = group;
        }
    }

    private static void ParseSorts(XElement root, ReportDesignerDocument document)
    {
        foreach (var sort in Child(Child(root, "DataDefinition"), "SortFields")?.Elements("SortField") ?? Enumerable.Empty<XElement>())
        {
            var fieldName = Attribute(sort, "Field") ?? Attribute(sort, "DataSource") ?? Attribute(sort, "FormulaName") ?? "";
            var field = ResolveDesignerField(document, fieldName);
            if (string.IsNullOrWhiteSpace(field.DisplayName))
                continue;

            var designerSort = new ReportDesignerSort
            {
                Field = CloneField(field),
                Direction = (Attribute(sort, "SortDirection") ?? Attribute(sort, "Direction") ?? "Ascending").Replace("Order", "", StringComparison.Ordinal),
                SortType = Attribute(sort, "SortType") ?? "RecordSortField"
            };
            document.Sorts.Add(designerSort);
            document.SourceItems[designerSort.Id] = sort;
        }
    }

    private static void ParseSummaries(XElement root, ReportDesignerDocument document)
    {
        var data = Child(root, "DataDefinition");
        foreach (var summary in (Child(data, "SummaryFields") ?? Child(data, "SummaryFieldDefinitions"))?.Elements("SummaryFieldDefinition") ?? Enumerable.Empty<XElement>())
        {
            var formula = Regex.Match(Attribute(summary, "FormulaName") ?? "", @"^\w+\s*\(\s*(\{[^}]+\})\s*(?:,\s*(\{[^}]+\}))?\s*\)$");
            var fieldName = Attribute(summary, "SummarizedField") ?? Attribute(summary, "Field") ?? Attribute(summary, "FieldName") ?? Attribute(summary, "DataSource") ?? formula.Groups[1].Value;
            var field = ResolveDesignerField(document, fieldName);
            if (string.IsNullOrWhiteSpace(field.DisplayName))
                continue;

            var designerSummary = new ReportDesignerSummary
            {
                Field = CloneField(field),
                Operation = Attribute(summary, "Operation") ?? Attribute(summary, "SummaryOperation") ?? "Sum",
                GroupName = formula.Groups[2].Success ? formula.Groups[2].Value : Attribute(summary, "GroupName") ?? ""
            };
            document.Summaries.Add(designerSummary);
            document.SourceItems[designerSummary.Id] = summary;
        }
    }

    internal static void ParseFilters(XElement root, ReportDesignerDocument document)
    {
        var selection = Child(root, MetadataElementName)?.Element("Selection");
        document.RecordSelectionFormula = Attribute(selection, "BaseFormula") ?? Child(Child(root, "DataDefinition"), "RecordSelectionFormula")?.Value ?? "";
        foreach (var filter in (selection ?? Child(Child(root, "DataDefinition"), "RecordSelection"))?.Elements("Filter") ?? Enumerable.Empty<XElement>())
        {
            var fieldName = Attribute(filter, "Field") ?? "";
            if (string.IsNullOrWhiteSpace(fieldName))
                continue;

            var field = ResolveDesignerField(document, fieldName);
            field.Type = Attribute(filter, "FieldType") ?? field.Type;
            document.Filters.Add(new ReportDesignerFilter
            {
                Field = CloneField(field),
                Operator = Attribute(filter, "Operator") ?? "is equal to",
                Value = Attribute(filter, "Value") ?? ""
            });
        }
    }

    private static ReportDesignerField ResolveDesignerField(ReportDesignerDocument document, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
            return new ReportDesignerField();

        var cleaned = fieldName.Trim().Trim('{', '}');
        var formulaReference = cleaned.StartsWith("@", StringComparison.Ordinal);
        if (formulaReference)
            cleaned = cleaned[1..];

        // "{@ItemNumber}" names the formula, never a database column that happens to share its name:
        // a report may sort on val({Items.ItemNumber}), and the text column would sort "0002" before "001".
        if (formulaReference && document.Fields.FirstOrDefault(candidate => candidate.IsFormula
                && (string.Equals(candidate.Name.TrimStart('@'), cleaned, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(candidate.Formula.Trim('{', '}').TrimStart('@'), cleaned, StringComparison.OrdinalIgnoreCase))) is { } formula)
            return formula;

        return document.Fields.FirstOrDefault(candidate =>
                   string.Equals(candidate.DisplayName, cleaned, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(candidate.Name, cleaned, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(candidate.Formula.Trim('{', '}').TrimStart('@'), cleaned, StringComparison.OrdinalIgnoreCase))
               ?? (ParseCrystalFieldReference(fieldName) is { } reference
                   ? new ReportDesignerField { Name = reference.Field, Table = reference.Table }
                   : new ReportDesignerField { Name = cleaned, IsFormula = fieldName.Trim().StartsWith("{@", StringComparison.Ordinal) });
    }

    private static void ParseSubreports(XElement root, ReportDesignerDocument document)
    {
        foreach (var reference in Child(root, "SubreportReferences")?.Elements("SubreportReference") ?? Enumerable.Empty<XElement>())
        {
            document.Subreports.Add(new ReportDesignerSubreport
            {
                Name = Attribute(reference, "Name") ?? "",
                FileName = Attribute(reference, "FileName") ?? ""
            });
        }
    }

    private static ReportDesignerPage ParsePage(XElement root)
    {
        var printOptions = Child(root, "PrintOptions");
        var margins = Child(printOptions, "PageMargins");
        return new ReportDesignerPage
        {
            Orientation = Attribute(printOptions, "PaperOrientation") ?? "Portrait",
            PaperSize = Attribute(printOptions, "PaperSize") ?? "PaperLetter",
            NoPrinter = ParseBool(Attribute(printOptions, "FlexKitNoPrinter")),
            ContentWidthTwips = ParseInt(Attribute(printOptions, "PageContentWidth"), 11520),
            ContentHeightTwips = ParseInt(Attribute(printOptions, "PageContentHeight"), 15120),
            MarginLeftTwips = ParseInt(Attribute(margins, "leftMargin"), 720),
            MarginTopTwips = ParseInt(Attribute(margins, "topMargin"), 720),
            MarginRightTwips = ParseInt(Attribute(margins, "rightMargin"), 720),
            MarginBottomTwips = ParseInt(Attribute(margins, "bottomMargin"), 720)
        };
    }

    private static string GetReportTitle(XElement root, string? sourceName)
    {
        var summaryTitle = Attribute(Child(root, "Summaryinfo"), "ReportTitle");
        if (!string.IsNullOrWhiteSpace(summaryTitle))
            return summaryTitle.Trim();

        var firstTitleText = Child(root, "ReportDefinition")?
            .Descendants("TextObject")
            .Select(text => Child(text, "Text")?.Value?.Trim())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (!string.IsNullOrWhiteSpace(firstTitleText))
            return firstTitleText!;

        return Path.GetFileNameWithoutExtension(sourceName) ?? Attribute(root, "Name") ?? "Untitled Report";
    }

    private static string InferKindFromObjectElement(XElement objectElement)
    {
        var kind = Attribute(objectElement, "Kind");
        if (ReportObjectCapabilities.UnsupportedCrystalKind(kind, objectElement.Name.LocalName) is { } unsupportedKind)
            return unsupportedKind;
        // Crystal's SDK export writes the object class as its kind ("FieldObject", "SubreportObject"); the designer and the
        // positioned runtime name the kind alone ("Field", "Subreport"), as the native converter writes it.
        if (!string.IsNullOrWhiteSpace(kind))
            return KindFromObjectClass(kind!) ?? kind!;

        return KindFromObjectClass(objectElement.Name.LocalName) ?? "Field";
    }

    private static string? KindFromObjectClass(string objectClass) => objectClass switch
    {
        "TextObject" => "Text",
        "FieldHeadingObject" => "FieldHeading",
        "SubreportObject" => "Subreport",
        "BoxObject" => "Box",
        "LineObject" => "Line",
        "PictureObject" => "Picture",
        "FieldObject" => "Field",
        _ => null
    };

    private static bool IsReportObjectElement(XElement element)
    {
        return element.Name.LocalName.EndsWith("Object", StringComparison.OrdinalIgnoreCase);
    }

    private static XElement? Child(XContainer? parent, string name)
    {
        return parent?.Elements().FirstOrDefault(element => string.Equals(element.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
    }

    private static XElement EnsureChild(XElement parent, string name)
    {
        var child = Child(parent, name);
        if (child != null)
            return child;

        child = new XElement(name);
        parent.Add(child);
        return child;
    }

    private static string? Attribute(XElement? element, string name)
    {
        return element?.Attributes().FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;
    }

    private static int ParseInt(string? value, int fallback = 0)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
    }

    private static int ParseMaxNumberOfLines(string? value)
    {
        if (value is null) return 0;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
            return parsed;
        throw new InvalidDataException("MaxNumberOfLines must be a non-negative integer; zero means unlimited.");
    }

    private static decimal ParseDecimal(string? value, decimal fallback = 0m)
    {
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
    }

    private static bool ParseBool(string? value, bool fallback = false)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        return value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private static ReportDesignerHighlightRule ParseHighlightRule(XElement? element)
    {
        if (element is null)
            return new ReportDesignerHighlightRule();

        return new ReportDesignerHighlightRule
        {
            Enabled = ParseBool(Attribute(element, "Enabled")),
            FieldName = Attribute(element, "FieldName") ?? "",
            Operator = Attribute(element, "Operator") ?? "is equal to",
            Value = Attribute(element, "Value") ?? "",
            FontStyle = Attribute(element, "FontStyle") ?? "Default",
            TextColor = Attribute(element, "TextColor") ?? "#000000",
            BackgroundColor = Attribute(element, "BackgroundColor") ?? "transparent",
            BorderStyle = Attribute(element, "BorderStyle") ?? "Default border style"
        };
    }

    private static string ToCrystalJoinType(string? joinType)
    {
        return joinType?.Trim().ToLowerInvariant() switch
        {
            "left outer" or "leftouter" => "LeftOuter",
            "right outer" or "rightouter" => "RightOuter",
            "full outer" or "fullouter" => "FullOuter",
            _ => "Inner"
        };
    }

    private static string FromCrystalJoinType(string? joinType)
    {
        return joinType?.Trim().ToLowerInvariant() switch
        {
            "leftouter" or "left outer" => "Left Outer",
            "rightouter" or "right outer" => "Right Outer",
            "fullouter" or "full outer" => "Full Outer",
            _ => "Inner"
        };
    }

    private static string MakeUniqueId(string stem, ISet<string> used)
    {
        var clean = Regex.Replace(stem, "[^A-Za-z0-9_-]+", "-").Trim('-');
        if (string.IsNullOrWhiteSpace(clean))
            clean = "item";

        var id = clean;
        var suffix = 2;
        while (!used.Add(id))
            id = $"{clean}-{suffix++}";

        return id;
    }

    private static string ColorFromElement(XElement? color, string fallback)
    {
        if (color == null)
            return fallback;

        var alpha = ParseInt(Attribute(color, "A"), 255);
        if (alpha == 0 && string.Equals(color.Name.LocalName, "BackgroundColor", StringComparison.OrdinalIgnoreCase))
            return "transparent";

        var r = ParseInt(Attribute(color, "R"), -1);
        var g = ParseInt(Attribute(color, "G"), -1);
        var b = ParseInt(Attribute(color, "B"), -1);
        if (r >= 0 && g >= 0 && b >= 0)
            return $"#{Math.Clamp(r, 0, 255):X2}{Math.Clamp(g, 0, 255):X2}{Math.Clamp(b, 0, 255):X2}".ToLowerInvariant();

        var name = Attribute(color, "Name");
        return string.Equals(name, "Black", StringComparison.OrdinalIgnoreCase) ? "#000000" : fallback;
    }

    private static XElement CreateColorElement(string elementName, string color, int alphaWhenTransparent)
    {
        var element = new XElement(elementName);
        SetColorElement(element, color, alphaWhenTransparent);
        return element;
    }

    private static void SetColorElement(XElement element, string color, int alphaWhenTransparent)
    {
        var (r, g, b, alpha) = ParseCssColor(color, alphaWhenTransparent);
        element.SetAttributeValue("Name", alpha == 0 ? "ffffffff" : $"ff{r:X2}{g:X2}{b:X2}".ToLowerInvariant());
        element.SetAttributeValue("A", alpha);
        element.SetAttributeValue("R", r);
        element.SetAttributeValue("G", g);
        element.SetAttributeValue("B", b);
    }

    private static (int R, int G, int B, int A) ParseCssColor(string? color, int alphaWhenTransparent)
    {
        if (string.IsNullOrWhiteSpace(color) || string.Equals(color, "transparent", StringComparison.OrdinalIgnoreCase))
            return (255, 255, 255, alphaWhenTransparent == 0 ? 0 : alphaWhenTransparent);

        var hex = color.Trim().TrimStart('#');
        if (hex.Length == 3)
            hex = string.Concat(hex.Select(ch => new string(ch, 2)));

        if (hex.Length == 6 && int.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
            int.TryParse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
            int.TryParse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            return (r, g, b, 255);

        return (0, 0, 0, 255);
    }

    private static string Lower(bool value) => value ? "true" : "false";

    private static string NormalizeCrystalType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return "";
        return type.StartsWith("crFieldValueType", StringComparison.OrdinalIgnoreCase) ? type["crFieldValueType".Length..] : type;
    }
}
