using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.CrystalCmd.Common;

namespace Majorsilence.CrystalCmd.Routing.Tests;

/// <summary>
/// The serviceable rule on the sample templates, and the router's three inputs in order.
/// </summary>
[TestFixture]
public class RoutingTests
{
    private static byte[] Template(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    // Every sample reads one table or none, and so does each of its subreports.
    [TestCase("thereport.rpt")]
    [TestCase("thereport_wth_parameters.rpt")]
    [TestCase("the_dotnet_dataset_report.rpt")]
    [TestCase("thereport_with_subreport_with_parameters.rpt")]
    [TestCase("thereport_with_subreport_with_dotnet_dataset.rpt")]
    [TestCase("the_dotnet_dataset_report_with_params_and_subreport.rpt")]
    [TestCase("analyzer_report.rpt")]
    public void Rule_OnTheSampleTemplates(string name)
    {
        var result = ServiceableRule.Evaluate(new Data(), Template(name));
        Assert.That(result.Serviceable, Is.True, result.ToString());
    }

    // An analysis pushes no tables, and is routed as the template alone says. No sample's
    // subreport alone reads two tables, so this takes one from majorsilence.crystal's public corpus when it is checked out
    // beside this repository.
    [Test]
    public void Rule_RefusesToAnalyzeATemplateWhoseSubreportReadsSeveralTables()
    {
        string path = Path.GetFullPath("../../../../../../../majorsilence.crystal/tests/rpt-corpus/benbrahim777__Top5USAsubCanada.rpt", AppContext.BaseDirectory);
        RequireCorpusFile(path);

        var result = ServiceableRule.Evaluate(null, File.ReadAllBytes(path));

        Assert.That(result.Serviceable, Is.False);
        Assert.That(result.ToString(), Does.Contain("subreport CanadaOrders.rpt reads 2 tables"));
    }

    [Test]
    public void Rule_ReadsTheRequestToo_AndNamesEveryReason()
    {
        var data = new Data { ExportAs = ExportTypes.WordDoc };
        data.SetEmptyTable("Company");
        data.SetEmptyTable("ReceiptLines");
        data.SetEmptyTable("cardslip.rpt", "SlipText");
        data.SubReportDataTables.Add(Pushed("CardSlip", "1"));

        var result = ServiceableRule.Evaluate(data, Template(Receipt));

        Assert.That(result.Serviceable, Is.False);
        Assert.That(result.Reasons, Has.Count.EqualTo(2));
        Assert.That(result.ToString(), Does.Contain("subreport cardslip.rpt reads 3 tables and the request pushes 2 of them, without SlipCopy").And.Contain("WordDoc"));
    }

    // A table may go by its index, from 0 as Crystal counts, or from 1 when none is 0.
    [TestCase("0", "1", null)]
    [TestCase("1", "2", null)]
    [TestCase("0", "ReceiptLines", null)]
    [TestCase("0", "2", "ReceiptLines")]
    [TestCase("1", "Company", "ReceiptLines")]
    public void Rule_CountsTablesPushedByIndex(string first, string second, string? missing)
    {
        var data = new Data();
        data.SetEmptyTable(first);
        data.SetEmptyTable(second);
        data.SetEmptyTable("cardslip.rpt", "0");
        data.SetEmptyTable("cardslip.rpt", "1");
        data.SetEmptyTable("cardslip.rpt", "2");

        var result = ServiceableRule.Evaluate(data, Template(Receipt));

        Assert.That(result.ToString(), missing is null ? Is.EqualTo("serviceable")
            : Does.Contain($"the report reads 2 tables and the request pushes 1 of them, without {missing}"));
    }

    // Its one subreport, the_dotnet_dataset_report.rpt, reads the table EMPLOYEE.
    private const string WithOneSubreport = "thereport_with_subreport_with_dotnet_dataset.rpt";

    private static SubReports Pushed(string subreport, string table) =>
        new() { ReportName = subreport, TableName = table, DataTable = "X\nString\n\"1\"\n" };

    // A caller that serves many templates pushes for every subreport any of them might have.
    // The backend skips the tables of one this template does not have, so they refuse nothing.
    [TestCase("the_dotnet_dataset_report.rpt", TestName = "Rule_DoesNotCountTablesForAnAbsentSubreport_InATemplateWithNone")]
    [TestCase(WithOneSubreport, TestName = "Rule_DoesNotCountTablesForAnAbsentSubreport_InATemplateWithAnother")]
    public void Rule_DoesNotCountTablesForAnAbsentSubreport(string template)
    {
        var data = new Data();
        data.SubReportDataTables.Add(Pushed("Signup", "Keys"));
        data.SubReportDataTables.Add(Pushed("Signup.rpt", "Keys"));
        data.SetEmptyTable("Signup", "Logo");
        data.SetEmptyTable("Signup.rpt", "Logo");
        var uploaded = new (string?, string)[] { (null, "EMPLOYEE"), ("Signup", "Text") };

        var result = ServiceableRule.Evaluate(data, Template(template), uploaded);

        Assert.That(result.Serviceable, Is.True, result.ToString());
    }

    // Callers that do not know which name a template uses push the table under both.
    [Test]
    public void Rule_TakesATablePushedUnderBothNames()
    {
        var data = new Data();
        data.SubReportDataTables.Add(Pushed("the_dotnet_dataset_report", "EMPLOYEE"));
        data.SubReportDataTables.Add(Pushed("The_Dotnet_Dataset_Report.RPT", "Employee"));
        var uploaded = new (string?, string)[] { ("the_dotnet_dataset_report", "1") };

        var result = ServiceableRule.Evaluate(data, Template(WithOneSubreport), uploaded);

        Assert.That(result.Serviceable, Is.True, result.ToString());
    }

    // The receipt's fields still name OldTotals, a table since taken out of it: nobody can
    // push that, and Crystal does not ask for it.
    [Test]
    public void Rule_AsksOnlyForTheTablesTheReportStillHas()
    {
        var both = new Data();
        both.AddData("Company", "X\nString\n\"1\"\n");
        both.SetEmptyTable("receiptlines");
        var one = new Data();
        one.AddData("Company", "X\nString\n\"1\"\n");
        one.AddData("OldTotals", "X\nString\n\"1\"\n");

        Assert.Multiple(() =>
        {
            Assert.That(ServiceableRule.Evaluate(both, Template(Receipt)).Reasons, Has.None.StartsWith("the report reads"));
            Assert.That(ServiceableRule.Evaluate(one, Template(Receipt)).Reasons,
                Has.One.StartsWith("the report reads 2 tables and the request pushes 1 of them, without ReceiptLines"));
        });
    }

    // The backend joins a subreport's tables with its own links, as it does the main report's.
    // One that is pushed nothing prints no rows: a caller leaves out the tables of a subreport
    // it suppresses, and Crystal does not ask for those either.
    [TestCase("CardPayment,SlipText,SlipCopy", null)]
    [TestCase("", null)]
    [TestCase("CardPayment,SlipCopy", "without SlipText")]
    [TestCase("Spare", "pushes 0 of them, without CardPayment, SlipText, SlipCopy")]
    public void Rule_ServesASubreportOnSeveralTables_WithAllOrNoneOfThem(string pushed, string? refusal)
    {
        var uploaded = new List<(string?, string)> { (null, "Company"), (null, "ReceiptLines") };
        uploaded.AddRange(pushed.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => ((string?)"CARDSLIP", t)));

        var result = ServiceableRule.Evaluate(new Data(), Template(Receipt), uploaded);

        if (refusal is null)
            Assert.That(result.Serviceable, Is.True, result.ToString());
        else
            Assert.That(result.Reasons.Single(), Does.StartWith("subreport cardslip.rpt reads 3 tables").And.Contain(refusal));
    }

    // The backend skips a table whose subreport has a blank name, so it is not the main report's.
    [TestCase("")]
    [TestCase(" ")]
    public void Rule_DoesNotCountATableWithABlankSubreportName(string blank)
    {
        var data = new Data();
        data.AddData("Company", "X\nString\n\"1\"\n");
        data.SubReportDataTables.Add(Pushed(blank, "ReceiptLines"));
        var uploaded = new (string?, string)[] { (null, "Company"), (blank, "ReceiptLines") };

        Assert.Multiple(() =>
        {
            Assert.That(ServiceableRule.Evaluate(data, Template(Receipt)).Reasons,
                Has.One.StartsWith("the report reads 2 tables and the request pushes 1 of them, without ReceiptLines"));
            Assert.That(ServiceableRule.Evaluate(new Data(), Template(Receipt), uploaded).Reasons,
                Has.One.StartsWith("the report reads 2 tables and the request pushes 1 of them, without ReceiptLines"));
        });
    }

    // One subreport's placed name is another's file name: the backend goes by the file names first.
    [TestCase("Subreport2", "Subreport2.rpt")]
    [TestCase("subreport2.RPT", "Subreport2.rpt")]
    [TestCase("Subreport1", "Subreport2.rpt")]
    [TestCase("Orders", "Orders.rpt")]
    [TestCase("Invoices", null)]
    public void Rule_FindsASubreportAsTheBackendDoes(string pushedTo, string? expected)
    {
        var placed = new List<SubreportObject>
        {
            new() { SubreportName = "Subreport2", ReportName = "Orders.rpt", Report = new ReportDefinition() },
            new() { SubreportName = "Subreport1", ReportName = "Subreport2.rpt", Report = new ReportDefinition() }
        };

        Assert.That(ServiceableRule.PushedTo(pushedTo, "Customer", placed)?.ReportName, Is.EqualTo(expected));
    }

    // A receipt on two unlinked tables, with subreports on one, two and three tables.
    private const string Receipt = "several_tables_with_subreports.rpt";

    // Roadmap 3.3 (#68): the backend joins one table per Crystal table with the template's
    // links, so a main report on several tables is served.
    [Test]
    public void Rule_ServesSeveralMainReportTables()
    {
        var data = new Data();
        data.AddData("A", "X\nString\n\"1\"\n");
        data.AddData("B", "X\nString\n\"1\"\n");

        Assert.That(ServiceableRule.Evaluate(data, Template("thereport.rpt")).Serviceable, Is.True);
    }

    [Test]
    public void Rule_ServesATemplateThatReadsSeveralTables_OnlyWhenEachIsPushed()
    {
        string path = Path.GetFullPath("../../../../../../../majorsilence.crystal/tests/rpt-corpus/benbrahim777__BeforeTV.rpt", AppContext.BaseDirectory);
        RequireCorpusFile(path);

        var template = File.ReadAllBytes(path);
        var both = new Data();
        both.AddData("Customer", "X\nString\n\"1\"\n");
        both.SetEmptyTable("Orders");
        var one = new Data();
        one.AddData("Orders", "X\nString\n\"1\"\n");

        Assert.Multiple(() =>
        {
            Assert.That(ServiceableRule.Evaluate(both, template).Serviceable, Is.True, ServiceableRule.Evaluate(both, template).ToString());
            Assert.That(ServiceableRule.Evaluate(new Data(), template, new (string?, string)[] { (null, "Customer"), (null, "Orders") }).Serviceable,
                Is.True, "v2's uploaded tables count");
            Assert.That(ServiceableRule.Evaluate(one, template).ToString(), Does.Contain("reads 2 tables and the request pushes 1"));
            Assert.That(ServiceableRule.Evaluate(new Data(), template).Serviceable, Is.False);
            Assert.That(ServiceableRule.Evaluate(null, template).Serviceable, Is.False, "an analysis is routed as before");
        });
    }

    // A v2 request's tables are uploaded beside the request; the rule counts them too.
    // A report from majorsilence.crystal's corpus. Without it the test is skipped, except
    // where CRYSTALCMD_REQUIRE_CORPUS says it must be there (CI fetches it), so that a
    // broken fetch or path cannot silently stop the test from running.
    private static void RequireCorpusFile(string path)
    {
        const string message = "needs a majorsilence.crystal checkout with its corpus downloaded, beside this one";
        if (Environment.GetEnvironmentVariable("CRYSTALCMD_REQUIRE_CORPUS") == "true")
            Assert.That(File.Exists(path), Is.True, $"{message}: {path}");
        Assume.That(File.Exists(path), Is.True, message);
    }

    [Test]
    public void Rule_RefusesWhatItCannotParse()
    {
        var result = ServiceableRule.Evaluate(new Data(), new byte[] { 1, 2, 3 });
        Assert.That(result.Serviceable, Is.False);
        Assert.That(result.Reasons.Single(), Does.Contain("could not be parsed"));
    }

    [Test]
    public void Router_TheRequestsChoiceComesFirst()
    {
        var template = Template("thereport.rpt");

        var crystal = BackendRouter.Route(new Data { Backend = RenderBackend.Crystal }, template, RenderBackend.RptEngine);
        var rptEngine = BackendRouter.Route(new Data { Backend = RenderBackend.RptEngine }, template, RenderBackend.Crystal);

        Assert.Multiple(() =>
        {
            Assert.That(crystal.Backend, Is.EqualTo(RenderBackend.Crystal));
            Assert.That(crystal.ReportsChannel, Is.EqualTo("crystal-reports"));
            Assert.That(crystal.AnalyzerChannel, Is.EqualTo("crystal-analyzer"));
            Assert.That(crystal.Reason, Does.Contain("the request"));
            Assert.That(rptEngine.Backend, Is.EqualTo(RenderBackend.RptEngine));
            Assert.That(rptEngine.ReportsChannel, Is.EqualTo("rptengine-reports"));
            Assert.That(rptEngine.AnalyzerChannel, Is.EqualTo("rptengine-analyzer"));
        });
    }

    [Test]
    public void Router_ThenTheServerDefault()
    {
        var template = Template("thereport.rpt");

        Assert.Multiple(() =>
        {
            Assert.That(BackendRouter.Route(new Data(), template, RenderBackend.Crystal).Backend, Is.EqualTo(RenderBackend.Crystal));
            Assert.That(BackendRouter.Route(new Data(), template, RenderBackend.RptEngine).Backend, Is.EqualTo(RenderBackend.RptEngine));
            Assert.That(BackendRouter.Route(null, template, RenderBackend.RptEngine).Backend, Is.EqualTo(RenderBackend.RptEngine), "an analysis has no request");
            Assert.That(BackendRouter.Route(new Data(), template, RenderBackend.Crystal).Reason, Does.Contain("the server default"));
        });
    }

    [Test]
    public void Router_AutoFollowsTheRule_AndSaysWhy()
    {
        var serviceable = BackendRouter.Route(new Data(), Template("the_dotnet_dataset_report.rpt"), RenderBackend.Auto);
        var wordDoc = new Data { ExportAs = ExportTypes.WordDoc };
        var not = BackendRouter.Route(wordDoc, Template("the_dotnet_dataset_report.rpt"), RenderBackend.Auto);

        Assert.Multiple(() =>
        {
            Assert.That(serviceable.Backend, Is.EqualTo(RenderBackend.RptEngine));
            Assert.That(serviceable.Reason, Does.Contain("serviceable rule"));
            Assert.That(not.Backend, Is.EqualTo(RenderBackend.Crystal));
            Assert.That(not.Reason, Does.Contain("WordDoc"));
        });
    }

    [Test]
    public void Router_RefusesAnExplicitRptEngineRequestTheRuleRejects_NamingTheRule()
    {
        var data = new Data { Backend = RenderBackend.RptEngine, ExportAs = ExportTypes.TEXT };

        var ex = Assert.Throws<BackendRefusedException>(() => BackendRouter.Route(data, Template("thereport.rpt"), RenderBackend.Crystal));

        Assert.That(ex!.Message, Does.Contain("RptEngine").And.Contain("TEXT"));
        Assert.That(ex.Serviceability.Reasons, Has.Count.EqualTo(1));
    }

    // An analysis pushes no tables and prints nothing, so how many tables the template reads
    // is no reason to refuse it. Auto still needs the rule, to choose a backend.
    [Test]
    public void Router_SendsAnAnalysisToRptEngine_HoweverManyTablesTheTemplateReads()
    {
        var template = Template(Receipt);
        Assert.That(ServiceableRule.Evaluate(null, template).ToString(),
            Does.Contain("the report reads 2 tables").And.Contain("subreport cardslip.rpt reads 3 tables"));

        var chosen = BackendRouter.Route(null, template, RenderBackend.RptEngine);
        var auto = BackendRouter.Route(null, template, RenderBackend.Auto);

        Assert.Multiple(() =>
        {
            Assert.That(chosen.Backend, Is.EqualTo(RenderBackend.RptEngine));
            Assert.That(chosen.AnalyzerChannel, Is.EqualTo("rptengine-analyzer"));
            Assert.That(auto.Backend, Is.EqualTo(RenderBackend.Crystal));
            Assert.That(auto.Reason, Does.Contain("the report reads 2 tables"));
        });
    }

    // A chart is refused for how it renders, so it is no reason to refuse an analysis either.
    // This report from majorsilence.crystal's public corpus has one.
    [Test]
    public void Router_SendsAnAnalysisOfAReportWithAChartToRptEngine()
    {
        string path = Path.GetFullPath("../../../../../../../majorsilence.crystal/tests/rpt-corpus/benbrahim777__Top5USAsubCanada.rpt", AppContext.BaseDirectory);
        RequireCorpusFile(path);
        var template = File.ReadAllBytes(path);
        Assert.That(ServiceableRule.Evaluate(null, template).ToString(), Does.Contain("has a chart"));

        Assert.That(BackendRouter.Route(null, template, RenderBackend.RptEngine).Backend, Is.EqualTo(RenderBackend.RptEngine));
    }

    // Only the analysis is let through: rendering the template still needs each table.
    [Test]
    public void Router_StillRefusesToRenderATemplateWhoseTablesAreNotPushed()
    {
        var ex = Assert.Throws<BackendRefusedException>(() => BackendRouter.Route(new Data(), Template(Receipt), RenderBackend.RptEngine));

        Assert.That(ex!.Message, Does.Contain("the report reads 2 tables and the request pushes 0"));
    }

    [Test]
    public void Router_RefusesToAnalyzeWhatItCannotParse()
    {
        var ex = Assert.Throws<BackendRefusedException>(() => BackendRouter.Route(null, new byte[] { 1, 2, 3 }, RenderBackend.RptEngine));

        Assert.That(ex!.Message, Does.Contain("could not be parsed"));
    }

    [TestCase(null, RenderBackend.Crystal)]
    [TestCase("", RenderBackend.Crystal)]
    [TestCase("nonsense", RenderBackend.Crystal)]
    [TestCase("crystal", RenderBackend.Crystal)]
    [TestCase("RptEngine", RenderBackend.RptEngine)]
    [TestCase("AUTO", RenderBackend.Auto)]
    public void TheDefaultSetting_ParsesCaseInsensitively_AndFallsBackToCrystal(string? setting, RenderBackend expected)
    {
        Assert.That(BackendRouter.ParseDefault(setting), Is.EqualTo(expected));
    }
}
