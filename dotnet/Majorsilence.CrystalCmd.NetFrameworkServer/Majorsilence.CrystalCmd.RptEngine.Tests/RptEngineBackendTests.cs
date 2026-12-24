using System.Data;
using Majorsilence.CrystalCmd.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Majorsilence.CrystalCmd.RptEngine.Tests;

/// <summary>
/// The backend end to end on the sample templates the Crystal worker's tests use: a
/// request in, a document out, with no SAP runtime on the machine.
/// </summary>
[TestFixture]
public class RptEngineBackendTests
{
    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, name);

    private static DataTable Employees()
    {
        var dt = new DataTable();
        dt.Columns.Add("EMPLOYEE_ID", typeof(int));
        dt.Columns.Add("LAST_NAME", typeof(string));
        dt.Rows.Add(1, "ZZZ-PUSHED-SMITH");
        dt.Rows.Add(2, "ZZZ-PUSHED-JONES");
        return dt;
    }

    private static void AssertPdf(ReportExport export)
    {
        Assert.That(export.Extension, Is.EqualTo("pdf"));
        Assert.That(export.MediaType, Is.EqualTo("application/pdf"));
        // thereport.rpt is one text object; its PDF is under a kilobyte on this engine.
        Assert.That(export.Content.Length, Is.GreaterThan(500));
        Assert.That(System.Text.Encoding.ASCII.GetString(export.Content, 0, 5), Is.EqualTo("%PDF-"));
        Assert.That(System.Text.Encoding.ASCII.GetString(export.Content, export.Content.Length - 32, 32), Does.Contain("%%EOF"));
    }

    [Test]
    public void Export_DatasetReport_WithPushedTable_IsAPdf()
    {
        var data = new Data();
        data.AddData("EMPLOYEE", Employees());

        var export = new RptEngineExporter(NullLogger.Instance).Export(Sample("the_dotnet_dataset_report.rpt"), data);

        AssertPdf(export);
    }

    [Test]
    public void Export_PlainReport_WithNoData_IsAPdf()
    {
        var export = new RptEngineExporter(NullLogger.Instance).Export(Sample("thereport.rpt"), new Data());
        AssertPdf(export);
    }

    [Test]
    public void Export_ParameterReport_TakesTheParameters()
    {
        var data = new Data();
        data.Parameters.Add("MyParameter", "My First Parameter");
        data.Parameters.Add("MyParameter2", true);

        var export = new RptEngineExporter(NullLogger.Instance).Export(Sample("thereport_wth_parameters.rpt"), data);

        AssertPdf(export);
    }

    // The words a report's PDF prints.
    private static List<string> Printed(string template, Data data, ILogger? logger = null)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(new RptEngineExporter(logger ?? NullLogger.Instance).Export(Sample(template), data).Content);
        return pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text).ToList();
    }

    // A caller that serves many templates pushes for every subreport any of them might have,
    // under both names, some of it with neither rows nor columns.
    [Test]
    public void Export_IgnoresTablesForASubreportTheTemplateDoesNotHave()
    {
        var data = new Data();
        data.AddData("EMPLOYEE", Employees());
        foreach (string name in new[] { "Signup", "Signup.rpt" })
        {
            data.AddData(name, "Keys", Employees());
            data.AddData(name, "Logo", new DataTable());
        }
        var log = new Warnings();

        var printed = Printed("the_dotnet_dataset_report.rpt", data, log);

        Assert.That(printed, Has.One.EqualTo("ZZZ-PUSHED-SMITH"));
        Assert.That(log.Where(w => w.Contains("no subreport named 'Signup")), Has.Exactly(4).Items);
    }

    // The template's one subreport is another one, and keeps its own rows.
    [Test]
    public void Export_LeavesTheOnlySubreportsDataAlone_WhenTablesAreForAnother()
    {
        var other = Employees();
        foreach (DataRow row in other.Rows) row["LAST_NAME"] = "ZZZ-NOT-FOR-THIS-ONE";
        var data = new Data();
        data.AddData("the_dotnet_dataset_report", "EMPLOYEE", Employees());
        data.AddData("the_dotnet_dataset_report.rpt", "EMPLOYEE", Employees());
        data.AddData("Signup", "Keys", other);
        data.AddData("Signup.rpt", "Logo", other);

        var printed = Printed("thereport_with_subreport_with_dotnet_dataset.rpt", data);

        Assert.That(printed, Has.One.EqualTo("ZZZ-PUSHED-SMITH"), "pushed under two names, printed once");
        Assert.That(printed, Does.Not.Contain("ZZZ-NOT-FOR-THIS-ONE"));
    }

    private static DataTable Rows(string columns, params object[][] rows)
    {
        var dt = new DataTable();
        foreach (var c in columns.Split(','))
            dt.Columns.Add(c, c is "Amount" or "TaxAmount" ? typeof(decimal) : c is "Id" or "PaymentId" ? typeof(int) : typeof(string));
        foreach (var r in rows) dt.Rows.Add(r);
        return dt;
    }

    // A receipt on two unlinked tables, whose footer has the taxes, a card slip on three
    // linked tables and a duplicate on the receipt's own two.
    private static Data ReceiptRequest(bool cardRows, bool duplicate)
    {
        var company = Rows("CompanyName,Phone", ["Acme", "555-0100"]);
        var lines = Rows("Item,Amount", ["Rink", 12.5m], ["Skates", 7.25m]);
        var data = new Data();
        data.AddData("Company", company);
        data.AddData("ReceiptLines", lines);
        // Under both names a template may use, as callers that serve many templates push.
        foreach (string taxes in new[] { "Taxes", "Taxes.rpt" })
            data.AddData(taxes, "ReceiptTaxes", Rows("TaxName,TaxAmount", ["HST", 2.57m]));
        data.AddData("cardslip.rpt", "CardPayment", cardRows ? Rows("Id,CardType", [1, "VISA"], [2, "UNCOPIED"]) : Rows("Id,CardType"));
        data.AddData("cardslip.rpt", "SlipText", cardRows ? Rows("Lang,Thanks", ["en", "Thanks"], ["fr", "Merci"]) : Rows("Lang,Thanks"));
        data.AddData("cardslip.rpt", "SlipCopy", cardRows ? Rows("PaymentId,Lang,CopyFor", [1, "en", "Merchant"], [1, "fr", "Client"]) : Rows("PaymentId,Lang,CopyFor"));
        data.AddData("membership.rpt", "Members", Rows("Name", ["ZZZ-NOT-IN-THIS-TEMPLATE"]));
        if (duplicate)
        {
            data.AddData("duplicate.rpt", "Company", company);
            data.AddData("duplicate.rpt", "ReceiptLines", lines);
        }
        return data;
    }

    // What Crystal prints from the same tables: each main table's rows with the other's, the
    // card slip's joined by its links, and a heading alone where there are no rows.
    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public void Export_AReceiptWhoseSubreportsReadSeveralTables_PrintsThemJoined(bool cardRows, bool duplicate)
    {
        var expected = new List<string> { "RECEIPT-HEADING", "Acme", "Rink", "12.50", "Acme", "Skates", "7.25", "HST", "2.57", "CARD-HEADING", "DUPLICATE-HEADING" };
        if (cardRows) expected.AddRange(["VISA", "Merchant", "Thanks", "VISA", "Client", "Merci"]);
        if (duplicate) expected.AddRange(["Acme", "Rink", "12.50", "Acme", "Skates", "7.25"]);

        var log = new Warnings();
        var printed = Printed("several_tables_with_subreports.rpt", ReceiptRequest(cardRows, duplicate), log);

        Assert.That(printed, Is.EquivalentTo(expected));
        Assert.That(log.Single(), Does.Contain("no subreport named 'membership.rpt'"));
    }

    private sealed class Warnings : List<string>, ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (level == LogLevel.Warning) Add(format(state, error));
        }
    }

    [TestCase(ExportTypes.CSV, "csv")]
    [TestCase(ExportTypes.RichText, "rtf")]
    [TestCase(ExportTypes.Excel, "xlsx")]
    [TestCase(ExportTypes.ExcelDataOnly, "xlsx")]
    public void Export_OtherFormats_CarryTheirExtension(ExportTypes exportAs, string extension)
    {
        var data = new Data { ExportAs = exportAs };
        data.AddData("EMPLOYEE", Employees());

        var export = new RptEngineExporter(NullLogger.Instance).Export(Sample("the_dotnet_dataset_report.rpt"), data);

        Assert.That(export.Extension, Is.EqualTo(extension));
        Assert.That(export.Content.Length, Is.GreaterThan(50));
        if (exportAs == ExportTypes.CSV)
            Assert.That(System.Text.Encoding.UTF8.GetString(export.Content), Does.Contain("ZZZ-PUSHED-SMITH"));
    }

    // The first page's size in points, from its MediaBox.
    private static (double Width, double Height) FirstPageSize(byte[] pdf)
    {
        var m = System.Text.RegularExpressions.Regex.Match(System.Text.Encoding.Latin1.GetString(pdf),
            @"/MediaBox\s*\[\s*0\s+0\s+([\d.]+)\s+([\d.]+)\s*\]");
        Assert.That(m.Success, Is.True, "no MediaBox in the PDF");
        return (double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    // The dataset sample names no paper, so Crystal prints it on its printer's: A4 against
    // an A4 printer, Letter against a Letter one. The worker is told which with
    // Worker:PrinterPaper. A4 is 841.9pt tall and comes out 841, the whole points Crystal
    // lays a page out on.
    [TestCase(null, 612.0, 792.0, TestName = "Export_ATemplateOnItsPrintersPaper_KeepsItsDesignedPageByDefault")]
    [TestCase("A4", 595.3, 841.0, TestName = "Export_ATemplateOnItsPrintersPaper_TakesTheConfiguredPrinterPaper")]
    public void Export_ATemplateOnItsPrintersPaper(string? setting, double width, double height)
    {
        var data = new Data();
        data.AddData("EMPLOYEE", Employees());
        var exporter = new RptEngineExporter(NullLogger.Instance, RptEngineExporter.ParsePrinterPaper(setting));

        var (w, h) = FirstPageSize(exporter.Export(Sample("the_dotnet_dataset_report.rpt"), data).Content);

        Assert.That(w, Is.EqualTo(width).Within(0.5));
        Assert.That(h, Is.EqualTo(height).Within(0.5));
    }

    // A template that names its own paper keeps it whatever the printer holds.
    [Test]
    public void Export_ATemplateWithItsOwnPage_IgnoresThePrinterPaper()
    {
        var exporter = new RptEngineExporter(NullLogger.Instance, Majorsilence.Crystal.Runtime.PaperSize.A4);

        var (w, h) = FirstPageSize(exporter.Export(Sample("thereport.rpt"), new Data()).Content);

        Assert.That((w, h), Is.EqualTo((612.0, 792.0)));
    }

    [TestCase("letter", 12240)]
    [TestCase(" A4 ", 11906)]
    [TestCase("Legal", 12240)]
    public void ParsePrinterPaper_TakesThePaperNames(string setting, int widthTwips)
    {
        Assert.That(RptEngineExporter.ParsePrinterPaper(setting)!.WidthTwips, Is.EqualTo(widthTwips));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    public void ParsePrinterPaper_EmptyIsNone(string? setting)
    {
        Assert.That(RptEngineExporter.ParsePrinterPaper(setting), Is.Null);
    }

    [Test]
    public void ParsePrinterPaper_AnythingElseIsAnError()
    {
        Assert.Throws<ArgumentException>(() => RptEngineExporter.ParsePrinterPaper("A3"));
    }

    [Test]
    public void Export_AnUnsupportedType_IsRefusedBeforeRendering()
    {
        var data = new Data { ExportAs = ExportTypes.TEXT };
        Assert.Throws<NotServiceableException>(() =>
            new RptEngineExporter(NullLogger.Instance).Export(Sample("thereport.rpt"), data));
    }

    [Test]
    public void Analyze_ReportWithSubreport_ListsParametersTablesAndSubreports()
    {
        var response = new RptEngineAnalyzer().Analyze(Sample("the_dotnet_dataset_report_with_params_and_subreport.rpt"));

        Assert.Multiple(() =>
        {
            Assert.That(response.Parameters, Is.EquivalentTo(new[] { "MyParameter", "MyParameter2" }));
            Assert.That(response.ParametersExtended.Keys, Does.Contain("MyParameter"));
            var table = response.DataTables.Single();
            Assert.That(table.DataTableName, Is.EqualTo("EMPLOYEE"));
            Assert.That(table.ColumnNames, Does.Contain("EMPLOYEE_ID"));
            var sub = response.SubReports.Single();
            Assert.That(sub.Parameters, Does.Contain("MyParameter"));
            Assert.That(sub.DataTables.Single().ColumnNames, Does.Contain("FIRST_NAME"));
            Assert.That(response.ReportObjects, Is.Not.Empty);
        });

        var fromBytes = new RptEngineAnalyzer().Analyze(File.ReadAllBytes(Sample("the_dotnet_dataset_report_with_params_and_subreport.rpt")));
        Assert.That(fromBytes.Parameters, Is.EquivalentTo(response.Parameters));
    }

    // Each table by name with its columns, for the report and for each subreport: what a
    // caller needs to know which tables to push.
    [Test]
    public void Analyze_AReportOnSeveralTables_ListsEachWithItsColumns()
    {
        var response = new RptEngineAnalyzer().Analyze(Sample("several_tables_with_subreports.rpt"));

        static string[] Tables(IEnumerable<FullReportAnalysisResponse.DataTableAnalysisDto> tables) =>
            tables.Select(t => $"{t.DataTableName}: {string.Join(", ", t.ColumnNames)}").ToArray();
        var subreports = response.SubReports.ToDictionary(s => s.SubreportName, s => Tables(s.DataTables));
        string[] receipt = ["Company: CompanyName, Phone", "ReceiptLines: Item, Amount"];
        Assert.Multiple(() =>
        {
            Assert.That(Tables(response.DataTables), Is.EquivalentTo(receipt));
            Assert.That(subreports.Keys, Is.EquivalentTo(new[] { "Taxes", "cardslip.rpt", "duplicate.rpt" }));
            Assert.That(subreports["Taxes"], Is.EquivalentTo(new[] { "ReceiptTaxes: TaxName, TaxAmount" }));
            Assert.That(subreports["cardslip.rpt"], Is.EquivalentTo(new[] { "CardPayment: Id, CardType", "SlipText: Lang, Thanks", "SlipCopy: PaymentId, Lang, CopyFor" }));
            Assert.That(subreports["duplicate.rpt"], Is.EquivalentTo(receipt));
        });
    }
}
