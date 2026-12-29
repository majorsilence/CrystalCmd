using Majorsilence.CrystalCmd.Client;
using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.Common.V2;
using UglyToad.PdfPig;

namespace Majorsilence.CrystalCmd.Testcontainers.Tests;

/// <summary>
/// Renders through the containers. The images of the version being built are not published yet,
/// so these run on local ones, named by CRYSTALCMD_TEST_API_IMAGE and
/// CRYSTALCMD_TEST_WORKER_IMAGE. They skip where those are unset, except where
/// CRYSTALCMD_REQUIRE_CONTAINERS says they must run (the Linux build pipeline).
/// </summary>
public class CrystalCmdContainersTests
{
    private CrystalCmdContainers? _crystal;

    [OneTimeSetUp]
    public async Task Start()
    {
        var apiImage = Environment.GetEnvironmentVariable("CRYSTALCMD_TEST_API_IMAGE");
        var workerImage = Environment.GetEnvironmentVariable("CRYSTALCMD_TEST_WORKER_IMAGE");
        if (string.IsNullOrEmpty(apiImage) || string.IsNullOrEmpty(workerImage))
        {
            const string message = "CRYSTALCMD_TEST_API_IMAGE and CRYSTALCMD_TEST_WORKER_IMAGE name no images to test.";
            if (Environment.GetEnvironmentVariable("CRYSTALCMD_REQUIRE_CONTAINERS") == "true")
                Assert.Fail(message);
            Assert.Ignore(message);
        }

        _crystal = new CrystalCmdContainers(new CrystalCmdOptions { ApiImage = apiImage!, WorkerImage = workerImage! });
        await _crystal.StartAsync();
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        if (_crystal is not null)
            await _crystal.DisposeAsync();
    }

    [Test]
    public async Task The_client_renders_pushed_rows()
    {
        using var client = _crystal!.CreateClient();
        await using var template = OpenTemplate();
        using var output = new MemoryStream();

        await client.ExportAsync(template, new ReportRequestV2 { ExportAs = ExportTypes.PDF },
            new ReportTables().Add("EMPLOYEE", TableData.From(Employees)), output);

        Assert.That(TextOf(output), Does.Contain("Rendered"));
    }

    // Applications under test may still call the v1 API, at BaseAddress.
    [Test]
    public async Task The_v1_api_renders_pushed_rows()
    {
        var data = new Data();
        data.AddData("EMPLOYEE", Employees);
#pragma warning disable CS0618
        var client = new Report(_crystal!.BaseAddress.ToString(), username: _crystal.Username, password: _crystal.Password);
#pragma warning restore CS0618

        await using var template = OpenTemplate();
        await using var stream = await client.GenerateAsync(data, template);
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);

        Assert.Multiple(() =>
        {
            Assert.That(client.LastRenderBackend, Is.EqualTo(RenderBackend.RptEngine));
            Assert.That(TextOf(bytes), Does.Contain("Rendered"));
        });
    }

    // An application with many templates pushes for every subreport any of them might have,
    // under both of the names a template may give it, some of it empty.
    [Test]
    public async Task Tables_for_subreports_the_template_does_not_have_are_ignored()
    {
        var data = new Data();
        data.AddData("EMPLOYEE", Employees);
        foreach (var subreport in new[] { "Signup", "Signup.rpt" })
        {
            data.AddData(subreport, "Keys", Employees);
            data.AddData(subreport, "Logo", new System.Data.DataTable());
        }

        Assert.That(await RenderV1(data, "the_dotnet_dataset_report.rpt"), Does.Contain("Rendered"));
    }

    // A receipt on two unlinked tables, with a card slip on three linked ones and a duplicate
    // the request pushes nothing for.
    [Test]
    public async Task A_subreport_on_several_tables_prints_them_joined()
    {
        var data = new Data();
        data.AddData("Company", new[] { new { CompanyName = "Acme", Phone = "555-0100" } });
        data.AddData("ReceiptLines", new[] { new { Item = "Rink", Amount = 12.5m } });
        data.AddData("Taxes", "ReceiptTaxes", new[] { new { TaxName = "HST", TaxAmount = 1.63m } });
        data.AddData("cardslip.rpt", "CardPayment", new[] { new { Id = 1, CardType = "VISA" } });
        data.AddData("cardslip.rpt", "SlipText", new[] { new { Lang = "en", Thanks = "Thanks" }, new { Lang = "fr", Thanks = "Merci" } });
        data.AddData("cardslip.rpt", "SlipCopy", new[] { new { PaymentId = 1, Lang = "fr", CopyFor = "Client" } });

        Assert.That(await RenderV1(data, "several_tables_with_subreports.rpt"),
            Does.Contain("Rink").And.Contain("HST").And.Contain("VISA").And.Contain("Merci").And.Not.Contain("Thanks"));
    }

    // An application may ask which tables a template reads before it pushes them.
    [Test]
    public async Task A_template_on_several_tables_is_analyzed()
    {
        using var http = new HttpClient();
        await using var template = File.OpenRead(Path.Combine(TestContext.CurrentContext.TestDirectory, "several_tables_with_subreports.rpt"));
        var analyzer = new ReportAnalyzer(template, http, username: _crystal!.Username, password: _crystal.Password, serverUrl: _crystal.BaseAddress.ToString());

        var analysis = await analyzer.FullAnalysis();

        Assert.Multiple(() =>
        {
            Assert.That(analysis.DataTables.Select(t => t.DataTableName), Is.EquivalentTo(new[] { "Company", "ReceiptLines" }));
            Assert.That(analysis.SubReports.Single(s => s.SubreportName == "cardslip.rpt").DataTables.Select(t => t.DataTableName),
                Is.EquivalentTo(new[] { "CardPayment", "SlipText", "SlipCopy" }));
        });
    }

    private async Task<string> RenderV1(Data data, string template)
    {
#pragma warning disable CS0618
        var client = new ReportWithRetry(_crystal!.BaseAddress.ToString(), username: _crystal.Username, password: _crystal.Password);
#pragma warning restore CS0618
        await using var file = File.OpenRead(Path.Combine(TestContext.CurrentContext.TestDirectory, template));
        await using var stream = await client.GenerateAsync(data, file);
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        return TextOf(bytes);
    }

    [Test]
    public async Task The_api_refuses_a_request_without_the_credentials()
    {
        using var http = new HttpClient { BaseAddress = _crystal!.BaseAddress };
        using var response = await http.PostAsync("/export", new StringContent("{}"));

        Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Logs_hold_both_containers_output()
    {
        var logs = await _crystal!.GetLogsAsync();

        Assert.That(logs, Does.Contain("--- api").And.Contain("IsHealthy = True"));
    }

    private static readonly Employee[] Employees =
    [
        new() { EMPLOYEE_ID = 1, FIRST_NAME = "Testcontainers", LAST_NAME = "Rendered" },
    ];

    private static FileStream OpenTemplate() =>
        File.OpenRead(Path.Combine(TestContext.CurrentContext.TestDirectory, "the_dotnet_dataset_report.rpt"));

    private static string TextOf(MemoryStream output)
    {
        using var pdf = PdfDocument.Open(output.ToArray());
        return string.Concat(pdf.GetPages().Select(p => p.Text));
    }

    private sealed class Employee
    {
        public int EMPLOYEE_ID { get; set; }
        public string FIRST_NAME { get; set; } = "";
        public string LAST_NAME { get; set; } = "";
    }
}
