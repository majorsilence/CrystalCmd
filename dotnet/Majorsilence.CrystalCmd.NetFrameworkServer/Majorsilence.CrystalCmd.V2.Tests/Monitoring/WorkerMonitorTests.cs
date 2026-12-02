using System.Net;
using System.Net.Sockets;
using System.Text;
using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.Monitoring;
using Majorsilence.CrystalCmd.WorkQueues;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Majorsilence.CrystalCmd.V2.Tests.Monitoring;

/// <summary>
/// The RptEngine worker's listener on real ports: health on one, /metrics on the other, with
/// readiness following the worker's render check and its queue loops.
/// </summary>
[TestFixture]
[NonParallelizable] // BackendHealthCheck keeps its verdict in static state.
public class WorkerMonitorTests
{
    private sealed class PdfExporter : IReportExporter
    {
        public ReportExport Export(string reportPath, Data data) =>
            new ReportExport(Encoding.ASCII.GetBytes("%PDF-1.4\n" + new string(' ', 200)), "pdf", "application/pdf");
    }

    private sealed class BrokenExporter : IReportExporter
    {
        public ReportExport Export(string reportPath, Data data) => throw new InvalidOperationException("the engine is broken");
    }

    private sealed class NoAnalyzer : IReportAnalyzer
    {
        public FullReportAnalysisResponse Analyze(string reportPath) => throw new NotSupportedException();
        public FullReportAnalysisResponse Analyze(byte[] reportTemplate) => throw new NotSupportedException();
    }

    private string _root = null!;

    [SetUp]
    public void CreateRoot() => _root = Path.Combine(Path.GetTempPath(), "crystalcmd-worker-monitor-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void DeleteRoot()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static IConfiguration Settings(int? healthPort, int? metricsPort) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [WorkerMonitor.HealthPortSetting] = healthPort?.ToString(),
            [MonitoringEndpoints.MetricsPortSetting] = metricsPort?.ToString()
        }).Build();

    private QueueProcessor Loop() =>
        new QueueProcessor(NullLogger.Instance, QueueChannels.RptEngineReports, new PdfExporter(), new NoAnalyzer(),
            () => new WorkQueue(new WorkQueueSqlDefs(SqlType.Sqlite), SqlType.Sqlite,
                $"Data Source={Path.Combine(_root, "queue.db")};", QueueChannels.RptEngineReports),
            Path.Combine(_root, "work"));

    private BackendHealthCheck RenderCheck(IReportExporter exporter) =>
        new BackendHealthCheck(NullLogger.Instance, exporter, Path.Combine(_root, "sample.rpt"),
            failureShouldExitProcess: false, checkInterval: TimeSpan.FromMilliseconds(200));

    private static async Task<HttpStatusCode> WaitFor(HttpClient http, string url, HttpStatusCode expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        HttpStatusCode last;
        do
        {
            using var response = await http.GetAsync(url);
            last = response.StatusCode;
            if (last == expected)
                return last;
            await Task.Delay(100);
        } while (DateTime.UtcNow < deadline);
        return last;
    }

    [Test]
    public void WithNeitherPortSet_TheWorkerListensOnNothing()
    {
        var app = WorkerMonitor.Build(Settings(null, null), "tests", RenderCheck(new PdfExporter()), Array.Empty<QueueProcessor>());

        Assert.That(app, Is.Null);
    }

    // The issue's own test: stop the render worker and its readiness turns red, while its
    // liveness stays green so nothing restarts it for a reason a restart cannot fix.
    [Test]
    public async Task Ready_FollowsTheRenderCheckAndTheQueueLoops_AndMetricsHaveTheirOwnPort()
    {
        int healthPort = FreePort(), metricsPort = FreePort();
        string health = $"http://127.0.0.1:{healthPort}", metrics = $"http://127.0.0.1:{metricsPort}";
        var render = RenderCheck(new PdfExporter());
        var loop = Loop();
        await using var app = WorkerMonitor.Build(Settings(healthPort, metricsPort), "crystalcmd-worker-tests", render, new[] { loop })!;
        using var http = new HttpClient();
        try
        {
            render.Start();
            loop.Start();
            await app.StartAsync();

            Assert.That(await WaitFor(http, health + "/healthz/ready", HttpStatusCode.OK), Is.EqualTo(HttpStatusCode.OK));
            using (var live = await http.GetAsync(health + "/healthz/live"))
                Assert.That(live.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            RenderMetrics.RecordRender("worker-monitor-tests", RenderMetrics.ExportKind, succeeded: true, TimeSpan.FromSeconds(1.5));
            using (var scrape = await http.GetAsync(metrics + "/metrics"))
            {
                Assert.That(scrape.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                var body = await scrape.Content.ReadAsStringAsync();
                Assert.That(body, Does.Contain("crystalcmd_renders_total{").And.Contain("backend=\"worker-monitor-tests\""));
                Assert.That(body, Does.Contain("crystalcmd_render_duration_seconds_bucket{"));
            }
            using (var notHere = await http.GetAsync(health + "/metrics"))
                Assert.That(notHere.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "/metrics is only on the metrics port");

            loop.Stop();

            Assert.That(await WaitFor(http, health + "/healthz/ready", HttpStatusCode.ServiceUnavailable), Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            using (var healthz = await http.GetAsync(health + "/healthz"))
                Assert.That(healthz.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            using (var live = await http.GetAsync(health + "/healthz/live"))
                Assert.That(live.StatusCode, Is.EqualTo(HttpStatusCode.OK), "a stopped loop is not a reason to restart");
        }
        finally
        {
            loop.Stop();
            render.Stop();
            await app.StopAsync();
        }
    }

    [Test]
    public async Task Ready_Is503_WhenTheSampleReportDoesNotRender()
    {
        int healthPort = FreePort();
        string health = $"http://127.0.0.1:{healthPort}";
        var render = RenderCheck(new BrokenExporter());
        var loop = Loop();
        await using var app = WorkerMonitor.Build(Settings(healthPort, null), "crystalcmd-worker-tests", render, new[] { loop })!;
        using var http = new HttpClient();
        try
        {
            loop.Start();
            render.Start();
            await app.StartAsync();

            Assert.That(await WaitFor(http, health + "/healthz/ready", HttpStatusCode.ServiceUnavailable), Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            Assert.That(loop.IsRunning, Is.True, "the loops are fine; it is the render that fails");
        }
        finally
        {
            loop.Stop();
            render.Stop();
            await app.StopAsync();
        }
    }
}
