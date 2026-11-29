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

    // A subreport renders from one flattened table. No sample has a subreport that reads two,
    // so this takes one from majorsilence.crystal's public corpus when it is checked out
    // beside this repository.
    [Test]
    public void Rule_RefusesATemplateWhoseSubreportReadsSeveralTables()
    {
        string path = Path.GetFullPath("../../../../../../../majorsilence.crystal/tests/rpt-corpus/benbrahim777__Top5USAsubCanada.rpt", AppContext.BaseDirectory);
        RequireCorpusFile(path);

        var result = ServiceableRule.Evaluate(null, File.ReadAllBytes(path));

        Assert.That(result.Serviceable, Is.False);
        Assert.That(result.ToString(), Does.Contain("subreport Subreport1 reads 2 tables"));
    }

    [Test]
    public void Rule_ReadsTheRequestToo_AndNamesEveryReason()
    {
        var data = new Data { ExportAs = ExportTypes.WordDoc };
        data.SetEmptyTable("Sub", "T");
        data.SubReportDataTables.Add(new SubReports { ReportName = "Sub.rpt", TableName = "U", DataTable = "X\nString\n\"1\"\n" });

        var result = ServiceableRule.Evaluate(data, Template("thereport.rpt"));

        Assert.That(result.Serviceable, Is.False);
        Assert.That(result.Reasons, Has.Count.EqualTo(2));
        Assert.That(result.ToString(), Does.Contain("2 tables to subreport Sub").And.Contain("WordDoc"));
    }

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
    [Test]
    public void Rule_CountsUploadedSubreportTables()
    {
        var uploaded = new (string?, string)[] { (null, "Orders"), (null, "Customer"), ("Sub.rpt", "A"), ("Sub", "B") };

        var result = ServiceableRule.Evaluate(new Data(), Template("thereport.rpt"), uploaded);

        Assert.That(result.Serviceable, Is.False);
        Assert.That(result.Reasons.Single(), Does.Contain("2 tables to subreport Sub"));
    }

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
