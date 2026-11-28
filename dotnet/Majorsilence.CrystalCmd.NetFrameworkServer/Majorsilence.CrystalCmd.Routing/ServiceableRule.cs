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
/// template (how many tables the report and its subreports read, cross-tabs, charts). A main
/// report on several tables is served when the request pushes a table for each: the backend
/// joins them with the links the template records. With fewer, it is not: a lone table would
/// be taken for the already joined data, where Crystal binds it to the one table it names. Parsing a template takes milliseconds, so this runs when the request arrives.
/// The worker applies the request half again when it renders, as the last line of defence.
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
        RequestReasons(data, reasons, uploaded);
        int? mainTables = data is null
            ? null
            : data.DataTables.Count + data.EmptyDataTables.Count + (uploaded?.Count(t => string.IsNullOrEmpty(t.SubReportName)) ?? 0);
        TemplateReasons(template, reasons, mainTables);
        return new Serviceability(reasons);
    }

    /// <summary>The request half of the rule, with no template needed.</summary>
    public static void RequestReasons(Data? data, List<string> reasons,
        IEnumerable<(string? SubReportName, string TableName)>? uploadedTables = null)
    {
        if (data is null) return;

        // A subreport takes one flattened table. The main report takes several, joined.
        var subreportTables = data.SubReportDataTables.Concat(data.EmptySubReportDataTables).Select(s => s.ReportName)
            .Concat((uploadedTables ?? []).Where(t => !string.IsNullOrEmpty(t.SubReportName)).Select(t => t.SubReportName));
        foreach (var crowded in subreportTables
                     .GroupBy(BareName, StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Count() > 1))
            reasons.Add($"the request pushes {crowded.Count()} tables to subreport {crowded.Key} and the backend renders a subreport from one flattened table");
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
    /// <param name="pushedMainTables">How many tables the request pushes the main report; null for an analysis.</param>
    public static void TemplateReasons(byte[] template, List<string> reasons, int? pushedMainTables = null)
    {
        ParseResult parsed;
        try
        {
            using var stream = new MemoryStream(template);
            parsed = RptParser.Parse(stream);
        }
        catch (Exception ex)
        {
            reasons.Add($"the template could not be parsed by the backend: {ex.Message}");
            return;
        }
        if (!parsed.Success || parsed.Report is null)
        {
            reasons.Add($"the template could not be parsed by the backend: {string.Join("; ", parsed.Errors)}");
            return;
        }

        var report = parsed.Report;
        int tableCount = TableCount(report);
        if (tableCount > 1 && (pushedMainTables is null || pushedMainTables < tableCount))
            reasons.Add(pushedMainTables is null
                ? $"the report reads {tableCount} tables"
                : $"the report reads {tableCount} tables and the request pushes {pushedMainTables}; the backend joins one pushed table per report table");

        foreach (var sub in AllSubreports(report).Where(s => s.Report is not null))
        {
            int subTables = TableCount(sub.Report!);
            if (subTables > 1)
                reasons.Add($"subreport {sub.SubreportName} reads {subTables} tables and the backend renders a subreport from one flattened table");
        }

        if (AllObjects(report).OfType<CrossTabObject>().Any())
            reasons.Add("the report has a cross-tab, whose rendering is not yet measured on the backend");
        if (AllObjects(report).OfType<ChartObject>().Any())
            reasons.Add("the report has a chart, whose rendering is not yet measured on the backend");
    }

    private static int TableCount(ReportDefinition report) =>
        report.Fields.OfType<DatabaseField>()
            .Select(f => f.TableName).Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();

    // A request names a subreport as the Crystal runtime does, often with ".rpt".
    private static string BareName(string? name) =>
        name is not null && name.EndsWith(".rpt", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name ?? string.Empty;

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
