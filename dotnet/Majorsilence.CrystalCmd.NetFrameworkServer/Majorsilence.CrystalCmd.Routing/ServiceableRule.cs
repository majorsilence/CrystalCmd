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
/// correctly today. It reads the request (the tables it pushes, export type) and parses the
/// template (the tables the report and its subreports read, cross-tabs, charts). A report or
/// subreport on several tables is served when the request pushes each one it reads: the
/// backend joins them with the links the template records. With one missing it is not: a lone
/// table would be taken for the already joined data, and Crystal itself fails such a report.
/// A subreport the request pushes nothing to is served, and prints no rows: Crystal fails
/// that too, but only when the subreport is not suppressed, which a caller that leaves its
/// tables out knows and the template alone does not say.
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
        var report = Parse(template, out string? failure);
        RequestReasons(data, reasons);
        if (report is null)
            reasons.Add(failure!);
        else
            TemplateReasons(report, reasons, data is null ? null : Pushed(data, uploadedTables));
        return new Serviceability(reasons);
    }

    /// <summary>
    /// Whether the backend can analyze a template: any it can parse. The rest of the rule is
    /// about rendering, and a caller may analyze a template to learn which tables to push.
    /// </summary>
    public static Serviceability EvaluateAnalysis(byte[] template)
    {
        if (template is null) throw new ArgumentNullException(nameof(template));
        return new Serviceability(Parse(template, out string? failure) is null ? [failure!] : []);
    }

    // The request half of the rule.
    private static void RequestReasons(Data? data, List<string> reasons)
    {
        switch (data?.ExportAs)
        {
            case ExportTypes.CrystalReport:
            case ExportTypes.TEXT:
            case ExportTypes.WordDoc:
                reasons.Add($"export type {data.ExportAs} has no equivalent on the backend");
                break;
        }
    }

    // The template half of the rule: its shape, and whether the request pushes the tables it
    // reads. An analysis pushes nothing (null), and Auto routes it on the shape alone.
    private static void TemplateReasons(ReportDefinition report, List<string> reasons, List<(string? Subreport, string Table)>? pushed)
    {
        TableReasons("the report", report, reasons, pushed?.Where(t => t.Subreport is null).Select(t => t.Table), noneIsServed: false);

        var placed = PlacedSubreports(report);
        var pushedTo = pushed?.Where(t => !string.IsNullOrWhiteSpace(t.Subreport))
            .Select(t => (Subreport: PushedTo(t.Subreport!, t.Table, placed), t.Table)).ToList();
        foreach (var sub in AllSubreports(report).Where(s => s.Report is not null))
            TableReasons($"subreport {Name(sub)}", sub.Report!, reasons,
                pushedTo?.Where(t => t.Subreport is not null && (ReferenceEquals(t.Subreport, sub) || sub.IsNamed(Name(t.Subreport)))).Select(t => t.Table), noneIsServed: true);

        if (AllObjects(report).OfType<CrossTabObject>().Any())
            reasons.Add("the report has a cross-tab, whose rendering is not yet measured on the backend");
        if (AllObjects(report).OfType<ChartObject>().Any())
            reasons.Add("the report has a chart, whose rendering is not yet measured on the backend");
    }

    // Whether a report or subreport has every table it reads. One that reads a single table
    // takes a single pushed one as its data, whatever its name.
    private static void TableReasons(string who, ReportDefinition report, List<string> reasons, IEnumerable<string>? pushedTables, bool noneIsServed)
    {
        var read = TablesRead(report);
        if (pushedTables is null)
        {
            if (read.Count > 1)
                reasons.Add($"{who} reads {read.Count} tables");
            return;
        }

        var listed = Tables(report);
        var names = pushedTables.ToList();
        int first = names.Any(n => int.TryParse(n, out int i) && i == 0) ? 0 : 1;
        var pushed = names.Select(name => TableName(name, listed, first)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (read.Count <= 1 || (pushed.Count == 0 && noneIsServed)) return;
        var missing = read.Where(t => !pushed.Contains(t)).ToList();
        if (missing.Count > 0)
            reasons.Add($"{who} reads {read.Count} tables and the request pushes {read.Count - missing.Count} of them, without {string.Join(", ", missing)}; the backend joins one pushed table per report table");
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

    // Every table the request pushes, with its subreport's name (null for the main report). One
    // pushed to a subreport with a blank name is nobody's: the backend skips it.
    private static List<(string? Subreport, string Table)> Pushed(Data data, IEnumerable<(string? SubReportName, string TableName)>? uploaded) =>
        data.DataTables.Keys.Concat(data.EmptyDataTables).Select(t => (Subreport: (string?)null, Table: t))
            .Concat(data.SubReportDataTables.Concat(data.EmptySubReportDataTables).Select(s => (Subreport: (string?)(s.ReportName ?? string.Empty), Table: s.TableName ?? string.Empty)))
            .Concat((uploaded ?? []).Select(t => (Subreport: t.SubReportName, Table: t.TableName)))
            .ToList();

    // The tables of a report, as the Crystal runtime lists them. A report's fields can still
    // name a table that was since taken out of it, which nobody can push, so they are asked
    // only when the template's table list could not be read.
    private static List<string> Tables(ReportDefinition report)
    {
        var listed = report.DataSources.SelectMany(d => d.Tables).Select(t => t.Alias.Length > 0 ? t.Alias : t.Name);
        return (listed.Any() ? listed : report.Fields.OfType<DatabaseField>().Select(f => f.TableName))
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Those the report takes a field from or links: the backend leaves the others out.
    private static List<string> TablesRead(ReportDefinition report) => Tables(report).Where(report.ReadsTable).ToList();

    // A pushed table's name, or the name of the table its index stands for. The first table is
    // 0 in a request that pushes a table 0, as in Crystal, and 1 in any other.
    private static string TableName(string? pushed, List<string> tables, int first) =>
        int.TryParse(pushed, out int index) && index >= first && index - first < tables.Count ? tables[index - first] : pushed ?? string.Empty;

    // Where a table pushed to a subreport goes, resolved as the backend's RequestTranslator
    // resolves it: the subreport of that name, or the template's only subreport when it has a
    // table of that name. Null when the template has no such subreport: the backend skips the
    // table with a warning, so it refuses nothing.
    internal static SubreportObject? PushedTo(string subreport, string table, List<SubreportObject> placed)
    {
        // By the imported file's name first, then by the placed object's.
        static string Bare(string n) => n.EndsWith(".rpt", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        return placed.FirstOrDefault(s => Same(Name(s), subreport))
            ?? placed.FirstOrDefault(s => Same(Bare(Name(s)), Bare(subreport.Trim())))
            ?? placed.FirstOrDefault(s => Same(Bare(s.SubreportName), Bare(subreport.Trim())))
            ?? (placed.Count == 1 && Tables(placed[0].Report!).Contains(table, StringComparer.OrdinalIgnoreCase) ? placed[0] : null);
    }

    private static string Name(SubreportObject sub) => sub.ReportName.Length > 0 ? sub.ReportName : sub.SubreportName;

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
