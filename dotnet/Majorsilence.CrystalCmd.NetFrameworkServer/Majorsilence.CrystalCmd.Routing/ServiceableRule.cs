using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.CrystalCmd.Common;

namespace Majorsilence.CrystalCmd.Routing;

/// <summary>What the rule decided, and every reason it said no.</summary>
public sealed class Serviceability
{
    public Serviceability(IReadOnlyList<string> reasons)
    {
        Reasons = reasons;
    }

    public bool Serviceable => Reasons.Count == 0;
    public IReadOnlyList<string> Reasons { get; }

    public override string ToString() => Serviceable ? "serviceable" : string.Join("; ", Reasons);
}

/// <summary>
/// The serviceable rule: whether the Majorsilence.Crystal backend can render a request
/// correctly today. It reads the request (subreport data, export type) and parses the
/// template (the tables the report and its subreports read, cross-tabs, charts). A main
/// report on several tables is served when the request pushes each one it reads: the backend
/// joins them with the links the template records. With one missing it is not: a lone table
/// would be taken for the already joined data, and Crystal itself fails such a report.
/// Parsing a template takes milliseconds, so this runs when the request arrives. The worker
/// refuses the same requests again when it renders, as the last line of defence.
/// </summary>
public static class ServiceableRule
{
    /// <param name="uploadedTables">
    /// Tables a v2 request uploaded beside <paramref name="data"/>: each one's subreport
    /// (null for the main report) and name.
    /// </param>
    public static Serviceability Evaluate(Data? data, byte[] template,
        IEnumerable<(string? SubReportName, string TableName)>? uploadedTables = null)
    {
        if (template is null) throw new ArgumentNullException(nameof(template));
        var reasons = new List<string>();
        var uploaded = uploadedTables?.ToList();
        var report = Parse(template, out string? failure);
        RequestReasons(data, reasons, uploaded, report);
        if (report is null)
            reasons.Add(failure!);
        else
            TemplateReasons(report, reasons, data is null ? null : MainTables(data, uploaded));
        return new Serviceability(reasons);
    }

    /// <summary>The request half of the rule.</summary>
    /// <param name="report">
    /// The template the request is for. A table for a subreport it does not have is not
    /// counted, as the backend skips it with a warning. Null when there is no template to ask:
    /// every subreport the request names is then taken to be there, so a request may be
    /// refused here that its template would have let through, never the other way round.
    /// </param>
    public static void RequestReasons(Data? data, List<string> reasons,
        IEnumerable<(string? SubReportName, string TableName)>? uploadedTables = null, ReportDefinition? report = null)
    {
        if (data is null) return;

        // A subreport takes one flattened table. The main report takes several, joined.
        var subreports = report is null ? null : PlacedSubreports(report);
        var pushed = data.SubReportDataTables.Concat(data.EmptySubReportDataTables)
            .Select(s => (Subreport: s.ReportName, Table: s.TableName))
            .Concat((uploadedTables ?? []).Where(t => !string.IsNullOrEmpty(t.SubReportName))
                .Select(t => (Subreport: t.SubReportName!, Table: t.TableName)))
            .Select(t => PushedTo(t.Subreport, t.Table, subreports))
            .OfType<(string Subreport, string Table)>();
        foreach (var subreport in pushed.GroupBy(t => t.Subreport, StringComparer.OrdinalIgnoreCase))
        {
            // The same table under "Sub" and "Sub.rpt" is one table: callers that do not know
            // which name a template uses push it under both.
            int tables = subreport.Select(t => t.Table).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (tables > 1)
                reasons.Add($"the request pushes {tables} tables to subreport {subreport.Key} and the backend renders a subreport from one flattened table");
        }
        switch (data.ExportAs)
        {
            case ExportTypes.CrystalReport:
            case ExportTypes.TEXT:
            case ExportTypes.WordDoc:
                reasons.Add($"export type {data.ExportAs} has no equivalent on the backend");
                break;
        }
    }

    /// <summary>The template half of the rule: its shape, from a parse.</summary>
    /// <param name="pushedMainTables">The tables the request pushes the main report, by name or 1-based index; null for an analysis.</param>
    public static void TemplateReasons(byte[] template, List<string> reasons, IReadOnlyCollection<string>? pushedMainTables = null)
    {
        if (Parse(template, out string? failure) is { } report)
            TemplateReasons(report, reasons, pushedMainTables);
        else
            reasons.Add(failure!);
    }

    internal static void TemplateReasons(ReportDefinition report, List<string> reasons, IReadOnlyCollection<string>? pushedMainTables)
    {
        var read = TablesRead(report);
        if (read.Count > 1)
        {
            if (pushedMainTables is null)
            {
                reasons.Add($"the report reads {read.Count} tables");
            }
            else
            {
                var listed = Tables(report);
                var pushed = pushedMainTables.Select(name => TableName(name, listed)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var missing = read.Where(t => !pushed.Contains(t)).ToList();
                if (missing.Count > 0)
                    reasons.Add($"the report reads {read.Count} tables and the request pushes {read.Count - missing.Count} of them, without {string.Join(", ", missing)}; the backend joins one pushed table per report table");
            }
        }

        // One pushed table is read by its columns' names alone. Several are joined, and their
        // columns are then read with the table's name, which a field can keep from a table since
        // taken out of the report: the backend would print those empty.
        var gone = FieldTables(report).Except(Tables(report), StringComparer.OrdinalIgnoreCase).Where(report.ReadsTable).ToList();
        if (gone.Count > 0 && (read.Count > 1 || pushedMainTables?.Count > 1))
            reasons.Add($"the report has fields of {string.Join(", ", gone)}, no longer one of its tables, which the backend prints empty when it joins several tables");

        foreach (var sub in AllSubreports(report).Where(s => s.Report is not null))
        {
            int subTables = TablesRead(sub.Report!).Count;
            if (subTables > 1)
                reasons.Add($"subreport {sub.SubreportName} reads {subTables} tables and the backend renders a subreport from one flattened table");
        }

        if (AllObjects(report).OfType<CrossTabObject>().Any())
            reasons.Add("the report has a cross-tab, whose rendering is not yet measured on the backend");
        if (AllObjects(report).OfType<ChartObject>().Any())
            reasons.Add("the report has a chart, whose rendering is not yet measured on the backend");
    }

    private static ReportDefinition? Parse(byte[] template, out string? failure)
    {
        try
        {
            using var stream = new MemoryStream(template);
            var parsed = RptParser.Parse(stream);
            failure = parsed.Success && parsed.Report is not null
                ? null
                : $"the template could not be parsed by the backend: {string.Join("; ", parsed.Errors)}";
            return failure is null ? parsed.Report : null;
        }
        catch (Exception ex)
        {
            failure = $"the template could not be parsed by the backend: {ex.Message}";
            return null;
        }
    }

    private static List<string> MainTables(Data data, List<(string? SubReportName, string TableName)>? uploaded) =>
        data.DataTables.Keys.Concat(data.EmptyDataTables)
            .Concat((uploaded ?? []).Where(t => string.IsNullOrEmpty(t.SubReportName)).Select(t => t.TableName))
            .ToList();

    // The tables of a report, as the Crystal runtime lists them. A report's fields can still
    // name a table that was since taken out of it, which nobody can push, so they are asked
    // only when the template's table list could not be read.
    private static List<string> Tables(ReportDefinition report)
    {
        var listed = report.DataSources.SelectMany(d => d.Tables).Select(t => t.Alias.Length > 0 ? t.Alias : t.Name);
        return (listed.Any() ? listed : FieldTables(report))
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> FieldTables(ReportDefinition report) =>
        report.Fields.OfType<DatabaseField>().Select(f => f.TableName).Where(t => !string.IsNullOrEmpty(t));

    // Those the report takes a field from or links: the backend leaves the others out.
    private static List<string> TablesRead(ReportDefinition report) => Tables(report).Where(report.ReadsTable).ToList();

    // A pushed table's name, or the name of the table its 1-based index stands for.
    private static string TableName(string? pushed, List<string> tables) =>
        int.TryParse(pushed, out int index) && index >= 1 && index <= tables.Count ? tables[index - 1] : pushed ?? string.Empty;

    // Where a table pushed to a subreport goes, resolved as the backend's RequestTranslator
    // resolves it: the subreport of that name, or the template's only subreport when it has a
    // table of that name. Null when the template has no such subreport.
    private static (string Subreport, string Table)? PushedTo(string? subreport, string? table, List<SubreportObject>? subreports)
    {
        string name = subreport ?? string.Empty;
        if (subreports is null)
            return (name.EndsWith(".rpt", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name, table ?? string.Empty);

        var target = subreports.FirstOrDefault(s => s.IsNamed(name));
        if (target is null && subreports.Count == 1 && Tables(subreports[0].Report!).Contains(table ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            target = subreports[0];
        if (target is null) return null;
        return (target.ReportName.Length > 0 ? target.ReportName : target.SubreportName, TableName(table, Tables(target.Report!)));
    }

    private static List<SubreportObject> PlacedSubreports(ReportDefinition report) =>
        report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Where(s => s.Report is not null).ToList();

    private static IEnumerable<SubreportObject> AllSubreports(ReportDefinition report)
    {
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
        {
            yield return sub;
            if (sub.Report is not null)
                foreach (var nested in AllSubreports(sub.Report))
                    yield return nested;
        }
    }

    // Every object in the report and its subreports, so a cross-tab or chart inside a
    // subreport counts too.
    private static IEnumerable<ReportObject> AllObjects(ReportDefinition report)
    {
        foreach (var o in report.Sections.SelectMany(s => s.Objects))
            yield return o;
        foreach (var sub in AllSubreports(report))
            if (sub.Report is not null)
                foreach (var o in sub.Report.Sections.SelectMany(s => s.Objects))
                    yield return o;
    }
}
