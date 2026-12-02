using Majorsilence.CrystalCmd.Monitoring;
using Majorsilence.CrystalCmd.WorkQueues;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Majorsilence.CrystalCmd.V2.Tests.Monitoring;

/// <summary>
/// The verdicts behind /healthz/ready, decided from state kept current in the background.
/// Each fails closed: no evidence, or old evidence, is not ready.
/// </summary>
[TestFixture]
public class HealthVerdictTests
{
    private static readonly DateTime Now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(75);

    // ---------------------------------------------------------------- the server's work queue

    [Test]
    public void Queue_BeforeTheFirstSample_IsNotReady() =>
        Assert.That(QueueHealthCheck.Evaluate(null, StaleAfter, Now).Status, Is.EqualTo(HealthStatus.Unhealthy));

    [Test]
    public void Queue_ThatAnsweredRecently_IsReady() =>
        Assert.That(QueueHealthCheck.Evaluate(QueueSample.Succeeded(Now.AddSeconds(-10), Array.Empty<QueueDepth>()), StaleAfter, Now).Status,
            Is.EqualTo(HealthStatus.Healthy));

    [Test]
    public void Queue_ThatFailedItsLastSample_IsNotReady_AndSaysOnlyTheErrorType()
    {
        var result = QueueHealthCheck.Evaluate(QueueSample.Failed(Now.AddSeconds(-1), "SqlException"), StaleAfter, Now);

        Assert.That(result.Status, Is.EqualTo(HealthStatus.Unhealthy));
        Assert.That(result.Description, Does.Contain("SqlException"));
    }

    [Test]
    public void Queue_WhoseLastSuccessIsStale_IsNotReady() =>
        Assert.That(QueueHealthCheck.Evaluate(QueueSample.Succeeded(Now - StaleAfter - TimeSpan.FromSeconds(1), Array.Empty<QueueDepth>()), StaleAfter, Now).Status,
            Is.EqualTo(HealthStatus.Unhealthy));

    // ---------------------------------------------------------------- a worker's render check

    [Test]
    public void Render_BeforeTheFirstCheck_IsNotReady() =>
        Assert.That(RenderHealthCheck.Evaluate(false, null, StaleAfter, Now).Status, Is.EqualTo(HealthStatus.Unhealthy));

    [Test]
    public void Render_ThatProducedAPdfRecently_IsReady() =>
        Assert.That(RenderHealthCheck.Evaluate(true, Now.AddSeconds(-30), StaleAfter, Now).Status, Is.EqualTo(HealthStatus.Healthy));

    [Test]
    public void Render_ThatDidNotProduceAPdf_IsNotReady() =>
        Assert.That(RenderHealthCheck.Evaluate(false, Now.AddSeconds(-30), StaleAfter, Now).Status, Is.EqualTo(HealthStatus.Unhealthy));

    [Test]
    public void Render_WhoseLastSuccessIsStale_IsNotReady() =>
        Assert.That(RenderHealthCheck.Evaluate(true, Now - StaleAfter - TimeSpan.FromSeconds(1), StaleAfter, Now).Status,
            Is.EqualTo(HealthStatus.Unhealthy));

    [Test]
    public void Render_GoesStaleAfterThreeMissedChecks_AndTimeForASlowRender() =>
        Assert.That(RenderHealthCheck.StaleAfter(TimeSpan.FromSeconds(60)), Is.EqualTo(TimeSpan.FromSeconds(210)));

    // ---------------------------------------------------------------- a worker's queue loops

    [Test]
    public void Loops_AllRunning_AreReady() =>
        Assert.That(QueueLoopsHealthCheck.Evaluate(new[] { ("rptengine-reports", true), ("rptengine-analyzer", true) }).Status,
            Is.EqualTo(HealthStatus.Healthy));

    [Test]
    public void Loops_OneStopped_IsNotReady_AndNamesItsChannel()
    {
        var result = QueueLoopsHealthCheck.Evaluate(new[] { ("rptengine-reports", true), ("rptengine-analyzer", false) });

        Assert.That(result.Status, Is.EqualTo(HealthStatus.Unhealthy));
        Assert.That(result.Description, Does.Contain("rptengine-analyzer"));
    }

    [Test]
    public void Loops_None_IsNotReady() =>
        Assert.That(QueueLoopsHealthCheck.Evaluate(Array.Empty<(string, bool)>()).Status, Is.EqualTo(HealthStatus.Unhealthy));

    // ---------------------------------------------------------------- settings

    private static IConfiguration Settings(string key, string? value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase("9464", 9464)]
    [TestCase(" 8080 ", 8080)]
    public void ReadPort_TakesAPortOrNothing(string? value, int? expected) =>
        Assert.That(MonitoringEndpoints.ReadPort(Settings("Metrics:Port", value), "Metrics:Port"), Is.EqualTo(expected));

    [TestCase("0")]
    [TestCase("65536")]
    [TestCase("-1")]
    [TestCase("metrics")]
    public void ReadPort_RefusesAnythingElse(string value) =>
        Assert.Throws<InvalidOperationException>(() => MonitoringEndpoints.ReadPort(Settings("Metrics:Port", value), "Metrics:Port"));

    [Test]
    public void QueueSampleInterval_DefaultsTo15Seconds() =>
        Assert.That(QueueMonitor.ReadInterval(Settings(QueueMonitor.IntervalSetting, null)), Is.EqualTo(TimeSpan.FromSeconds(15)));

    [TestCase("0")]
    [TestCase("soon")]
    public void QueueSampleInterval_RefusesAnythingButPositiveSeconds(string value) =>
        Assert.Throws<InvalidOperationException>(() => QueueMonitor.ReadInterval(Settings(QueueMonitor.IntervalSetting, value)));
}
