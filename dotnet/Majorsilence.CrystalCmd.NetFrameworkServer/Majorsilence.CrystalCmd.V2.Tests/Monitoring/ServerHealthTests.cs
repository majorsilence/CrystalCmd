using System.Data;
using System.Net;
using Majorsilence.CrystalCmd.Client;
using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.Common.V2;
using Majorsilence.CrystalCmd.V2.Tests.EndToEnd;
using Majorsilence.CrystalCmd.WorkQueues;

namespace Majorsilence.CrystalCmd.V2.Tests.Monitoring;

/// <summary>
/// The server's probes and metrics, through the real server and a real RptEngine worker on
/// their shared SQLite queue. The probes are called without credentials, as a kubelet does.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ServerHealthTests
{
    private V2Server _server = null!;

    [OneTimeSetUp]
    public void Start() => _server = new V2Server(
        ("Health__QueueSampleSeconds", "1"),
        // Exported on that port only. The in-process test server has no ports, so only the app
        // port's side shows here; WorkerMonitorTests scrapes a real metrics port.
        ("Metrics__Port", "9464"));

    [OneTimeTearDown]
    public async Task Stop() => await _server.DisposeAsync();

    private HttpClient Anonymous()
    {
        var http = _server.Http();
        http.DefaultRequestHeaders.Authorization = null;
        return http;
    }

    private static async Task<HttpStatusCode> WaitFor(HttpClient http, string path, HttpStatusCode expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        HttpStatusCode last;
        do
        {
            using var response = await http.GetAsync(path);
            last = response.StatusCode;
            if (last == expected)
                return last;
            await Task.Delay(200);
        } while (DateTime.UtcNow < deadline);
        return last;
    }

    private WorkQueue Queue() =>
        new WorkQueue(new WorkQueueSqlDefs(SqlType.Sqlite), SqlType.Sqlite, _server.QueueConnection, "tests");

    [Test]
    public async Task Live_Is200_WithoutCredentials()
    {
        using var http = Anonymous();
        using var response = await http.GetAsync("/healthz/live");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task Ready_And_Healthz_Are200_WithoutCredentials_OnceTheQueueDatabaseAnswers()
    {
        using var http = Anonymous();

        Assert.That(await WaitFor(http, "/healthz/ready", HttpStatusCode.OK), Is.EqualTo(HttpStatusCode.OK));
        using var healthz = await http.GetAsync("/healthz");
        Assert.That(healthz.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    // These answered 200 whatever state the server was in. Every request goes through the
    // queue database to a worker, so without it the server can serve nothing: readiness says
    // so, and says so again when the database is back. Liveness does not change: a restart
    // would not bring the database back.
    [Test]
    public async Task Ready_Is503_WhileTheQueueDatabaseCannotBeQueried_AndRecovers()
    {
        using var http = Anonymous();
        Assert.That(await WaitFor(http, "/healthz/ready", HttpStatusCode.OK), Is.EqualTo(HttpStatusCode.OK), "ready before the database breaks");

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(_server.QueueConnection))
        {
            await connection.OpenAsync();
            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE WorkQueue;";
            await drop.ExecuteNonQueryAsync();
        }
        try
        {
            Assert.That(await WaitFor(http, "/healthz/ready", HttpStatusCode.ServiceUnavailable), Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            using var healthz = await http.GetAsync("/healthz");
            Assert.That(healthz.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            using var live = await http.GetAsync("/healthz/live");
            Assert.That(live.StatusCode, Is.EqualTo(HttpStatusCode.OK), "liveness never depends on the database");
        }
        finally
        {
            await Queue().Migrate();
        }

        Assert.That(await WaitFor(http, "/healthz/ready", HttpStatusCode.OK), Is.EqualTo(HttpStatusCode.OK), "ready again once the database answers");
    }

    [Test]
    public async Task Status_StillAnswersWithTheVersion()
    {
        using var http = Anonymous();
        using var response = await http.GetAsync("/status");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.StartWith("I'm alive"));
    }

    [Test]
    public async Task Metrics_AreNotServedOnTheAppPort()
    {
        using var http = Anonymous();
        using var response = await http.GetAsync("/metrics");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    // What a dashboard of renders by backend is drawn from: the server counts each request it
    // puts on a backend's queue, the worker each item it renders, both under the backend.
    [Test]
    public async Task AReport_IsCountedAsRoutedByTheServer_AndRenderedByTheWorker_UnderItsBackend()
    {
        using var recorder = new MeterRecorder();
        var table = new DataTable();
        table.Columns.Add("EMPLOYEE_ID", typeof(int));
        table.Columns.Add("LAST_NAME", typeof(string));
        table.Rows.Add(1, "ZZZ-METRICS");

        using var client = _server.Client();
        using var rpt = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "the_dotnet_dataset_report.rpt"));
        using var output = new MemoryStream();
        var done = await client.ExportAsync(rpt, new ReportRequestV2 { ExportAs = ExportTypes.CSV },
            new ReportTables().Add("EMPLOYEE", TableData.From(table)), output);

        Assert.That(done.Status, Is.EqualTo(ReportStateV2.Completed));
        Assert.That(recorder.Of("crystalcmd.reports.routed", ("backend", "RptEngine"), ("kind", "export")).Count(), Is.EqualTo(1));
        Assert.That(recorder.Of("crystalcmd.renders", ("backend", "RptEngine"), ("kind", "export"), ("outcome", "success")).Count(), Is.EqualTo(1));
        Assert.That(recorder.Of("crystalcmd.render.duration", ("backend", "RptEngine"), ("kind", "export"), ("outcome", "success")).Single().Value,
            Is.GreaterThan(0));
    }

    // The queue's backlog per channel, from the background sample: an empty queue reads as 0
    // for every channel a worker serves, not as a gap.
    [Test]
    public async Task QueueDepth_IsReportedForEveryWorkerChannel()
    {
        using var http = Anonymous();
        Assert.That(await WaitFor(http, "/healthz/ready", HttpStatusCode.OK), Is.EqualTo(HttpStatusCode.OK), "sampled at least once");
        using var recorder = new MeterRecorder();

        recorder.Observe();

        var depth = recorder.Of("crystalcmd.queue.depth").ToList();
        foreach (var channel in new[] { QueueChannels.CrystalReports, QueueChannels.CrystalAnalyzer, QueueChannels.RptEngineReports, QueueChannels.RptEngineAnalyzer })
        {
            Assert.That(depth.Count(d => d.Tags["channel"] == channel && d.Tags["status"] == "pending"), Is.EqualTo(1), channel);
            Assert.That(depth.Count(d => d.Tags["channel"] == channel && d.Tags["status"] == "processing"), Is.EqualTo(1), channel);
        }
    }
}
