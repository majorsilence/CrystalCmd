using System.Data;
using System.Net;
using System.Text;
using Majorsilence.CrystalCmd.Client;
using Majorsilence.CrystalCmd.Common;
using Newtonsoft.Json;

namespace Majorsilence.CrystalCmd.V2.Tests.EndToEnd;

/// <summary>
/// The synchronous v1 endpoints, <c>/analyzer</c> and <c>/export</c>, answer with the result
/// when a worker finishes in time and with an error that says so when none does.
/// </summary>
[TestFixture]
[NonParallelizable]
public class SynchronousTimeoutTests
{
    private static readonly (string, string) OneSecond = ("Limits__SynchronousWaitSeconds", "1");

    private static FileStream OpenTemplate() =>
        File.OpenRead(Path.Combine(AppContext.BaseDirectory, "the_dotnet_dataset_report.rpt"));

    private static MultipartFormDataContent Form(Data? data = null)
    {
        var form = new MultipartFormDataContent();
        if (data != null) form.Add(new StringContent(JsonConvert.SerializeObject(data), Encoding.UTF8, "application/json"), "reportdata");
        form.Add(new StreamContent(OpenTemplate()), "reporttemplate", "report.rpt");
        return form;
    }

    [Test]
    public async Task AnAnalysisNotFinishedInTime_IsAnsweredWithAnErrorThatNamesThePollEndpoint()
    {
        await using var server = new V2Server(OneSecond);
        using var http = server.Http();

        using var response = await http.PostAsync("analyzer", Form());
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.GatewayTimeout), body);
        Assert.That(body, Does.Contain("not finished within 1 second").And.Contain("/analyzer/poll"));
    }

    [Test]
    public async Task AnAnalysisNotFinishedInTime_IsAnExceptionWithTheMessageInTheClient()
    {
        await using var server = new V2Server(OneSecond);
        using var http = server.Http();
        using var template = OpenTemplate();
        var analyzer = new ReportAnalyzer(template, http, username: V2Server.User, password: V2Server.Password, serverUrl: "http://localhost");

        Assert.That(async () => await analyzer.FullAnalysis(),
            Throws.InstanceOf<HttpRequestException>().With.Message.Contains("/analyzer/poll"));
    }

    [Test]
    public async Task AnAnalysisFinishedInTime_IsAnsweredWithTheAnalysis()
    {
        await using var server = new V2Server();
        server.StartWorker(QueueChannels.RptEngineAnalyzer);
        using var http = server.Http();

        using var response = await http.PostAsync("analyzer", Form());
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        Assert.That(response.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/json"));
        var analysis = JsonConvert.DeserializeObject<FullReportAnalysisResponse>(body)!;
        Assert.That(analysis.DataTables.Select(t => t.DataTableName), Does.Contain("EMPLOYEE"));
    }

    [Test]
    public async Task AReportNotFinishedInTime_IsAnsweredWithAnErrorThatNamesThePollEndpoint()
    {
        await using var server = new V2Server(OneSecond);
        using var http = server.Http();

        // No worker serves the Crystal channel here.
        using var response = await http.PostAsync("export", Form(new Data { Backend = RenderBackend.Crystal }));
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.GatewayTimeout), body);
        Assert.That(body, Does.Contain("not finished within 1 second").And.Contain("/export/poll"));
    }

    [Test]
    public async Task AReportFinishedInTime_IsAnsweredWithTheDocument()
    {
        await using var server = new V2Server();
        using var http = server.Http();
        var employees = new DataTable();
        employees.Columns.Add("EMPLOYEE_ID", typeof(int));
        employees.Columns.Add("LAST_NAME", typeof(string));
        employees.Rows.Add(1, "ZZZ-PUSHED-SMITH");
        var data = new Data { ExportAs = ExportTypes.CSV };
        data.AddData("EMPLOYEE", employees);

        using var response = await http.PostAsync("export", Form(data));
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        Assert.That(body, Does.Contain("ZZZ-PUSHED-SMITH"));
    }
}
