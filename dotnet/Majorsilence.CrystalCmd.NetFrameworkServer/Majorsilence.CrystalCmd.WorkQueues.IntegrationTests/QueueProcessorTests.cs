using Majorsilence.CrystalCmd.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace Majorsilence.CrystalCmd.WorkQueues.IntegrationTests;

/// <summary>
/// The processing loop itself, on SQLite so no container is needed.
/// </summary>
[TestFixture]
[Category("Integration")]
[Category("Sqlite")]
public class QueueProcessorTests
{
    private sealed class FixedExporter : IReportExporter
    {
        public ReportExport Export(string reportPath, Data data) =>
            new ReportExport(new byte[] { 1, 2, 3 }, "pdf", "application/pdf");
    }

    private sealed class NoAnalyzer : IReportAnalyzer
    {
        public FullReportAnalysisResponse Analyze(string reportPath) => throw new NotSupportedException();
        public FullReportAnalysisResponse Analyze(byte[] reportTemplate) => throw new NotSupportedException();
    }

    private sealed class FailingExporter : IReportExporter
    {
        public ReportExport Export(string reportPath, Data data) => throw new InvalidOperationException("the backend failed");
    }

    /// <summary>
    /// The render measurements for one backend name. Each test uses a name of its own, so
    /// renders by other tests in the same process are not counted.
    /// </summary>
    private sealed class RenderRecorder : IDisposable
    {
        private readonly System.Diagnostics.Metrics.MeterListener _listener = new();
        private readonly string _backend;

        public RenderRecorder(string backend)
        {
            _backend = backend;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == RenderMetrics.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument.Name, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument.Name, value, tags));
            _listener.Start();
        }

        public System.Collections.Concurrent.ConcurrentQueue<(string Instrument, double Value, string Kind, string Outcome)> Seen { get; } = new();

        private void Record(string instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? backend = null, kind = null, outcome = null;
            foreach (var tag in tags)
            {
                if (tag.Key == RenderMetrics.BackendTag) backend = tag.Value as string;
                else if (tag.Key == RenderMetrics.KindTag) kind = tag.Value as string;
                else if (tag.Key == RenderMetrics.OutcomeTag) outcome = tag.Value as string;
            }
            if (backend == _backend)
                Seen.Enqueue((instrument, value, kind ?? "", outcome ?? ""));
        }

        public int Count(string instrument, string kind, string outcome) =>
            Seen.Count(m => m.Instrument == instrument && m.Kind == kind && m.Outcome == outcome);

        public void Dispose() => _listener.Dispose();
    }

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), $"crystalcmd-queueprocessor-{Guid.NewGuid():N}");

    private static Func<WorkQueue> QueueFactory(string root, string channel) => () =>
        new WorkQueue(new WorkQueueSqlDefs(SqlType.Sqlite), SqlType.Sqlite,
            $"Data Source={Path.Combine(root, "queue.db")};", channel, WorkQueue.DefaultLeaseMinutes);

    private static void Cleanup(string root)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, true); } catch (IOException) { }
    }

    // What a dashboard of renders by backend is built from: every item a loop takes is
    // counted once, with its backend, whether it was a render or an analysis, and whether
    // it worked, and its duration is recorded with the same tags.
    [Test]
    public async Task EachItem_IsCountedAndTimed_ByBackendKindAndOutcome()
    {
        string backend = "test-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        string root = NewRoot();
        using var recorder = new RenderRecorder(backend);
        var working = new QueueProcessor(NullLogger.Instance, "working", new FixedExporter(), new NoAnalyzer(),
            QueueFactory(root, "working"), Path.Combine(root, "work")) { Backend = backend };
        var failing = new QueueProcessor(NullLogger.Instance, "failing", new FailingExporter(), new NoAnalyzer(),
            QueueFactory(root, "failing"), Path.Combine(root, "work")) { Backend = backend };
        try
        {
            Directory.CreateDirectory(root);
            await QueueFactory(root, "working")().Migrate();
            await QueueFactory(root, "working")().Enqueue(new QueueItem { Id = Guid.NewGuid().ToString(), ReportTemplate = new byte[] { 0 }, Data = new Data() });
            // No data: an analysis, which this analyzer refuses.
            await QueueFactory(root, "working")().Enqueue(new QueueItem { Id = Guid.NewGuid().ToString(), ReportTemplate = new byte[] { 0 } });
            await QueueFactory(root, "failing")().Enqueue(new QueueItem { Id = Guid.NewGuid().ToString(), ReportTemplate = new byte[] { 0 }, Data = new Data() });

            working.Start();
            failing.Start();
            for (int i = 0; i < 100; i++)
            {
                if (recorder.Count("crystalcmd.renders", RenderMetrics.ExportKind, RenderMetrics.SuccessOutcome) >= 1
                    && recorder.Count("crystalcmd.renders", RenderMetrics.ExportKind, RenderMetrics.FailureOutcome) >= 1
                    && recorder.Count("crystalcmd.renders", RenderMetrics.AnalysisKind, RenderMetrics.FailureOutcome) >= 1)
                    break;
                await Task.Delay(100);
            }
        }
        finally
        {
            working.Stop();
            failing.Stop();
            Cleanup(root);
        }

        Assert.That(recorder.Count("crystalcmd.renders", RenderMetrics.ExportKind, RenderMetrics.SuccessOutcome), Is.EqualTo(1));
        Assert.That(recorder.Count("crystalcmd.renders", RenderMetrics.ExportKind, RenderMetrics.FailureOutcome), Is.GreaterThanOrEqualTo(1));
        Assert.That(recorder.Count("crystalcmd.renders", RenderMetrics.AnalysisKind, RenderMetrics.FailureOutcome), Is.GreaterThanOrEqualTo(1));
        Assert.That(recorder.Count("crystalcmd.render.duration", RenderMetrics.ExportKind, RenderMetrics.SuccessOutcome), Is.EqualTo(1));
        Assert.That(recorder.Seen.Where(m => m.Instrument == "crystalcmd.render.duration").Select(m => m.Value), Is.All.GreaterThanOrEqualTo(0));
    }

    [TestCase("crystal-reports", "Crystal")]
    [TestCase("crystal-analyzer", "Crystal")]
    [TestCase("rptengine-reports", "RptEngine")]
    [TestCase("rptengine-analyzer", "RptEngine")]
    [TestCase("reports", "unknown")]
    public void Backend_DefaultsFromTheChannel(string channel, string backend)
    {
        var processor = new QueueProcessor(NullLogger.Instance, channel, new FixedExporter(), new NoAnalyzer(),
            () => throw new InvalidOperationException("not started"), NewRoot());

        Assert.That(processor.Backend, Is.EqualTo(backend));
    }

    // A worker's readiness reads this. A loop that ends on its own leaves the process up and
    // its channel unserved, which nothing else shows.
    [Test]
    public async Task IsRunning_FromStartUntilTheLoopEnds_WhetherStoppedOrFailed()
    {
        string root = NewRoot();
        var stopped = new QueueProcessor(NullLogger.Instance, "reports", new FixedExporter(), new NoAnalyzer(),
            QueueFactory(root, "reports"), Path.Combine(root, "work"));
        var failed = new QueueProcessor(NullLogger.Instance, "reports", new FixedExporter(), new NoAnalyzer(),
            () => throw new InvalidOperationException("the queue could not be created"), Path.Combine(root, "work"));
        try
        {
            Directory.CreateDirectory(root);
            Assert.That(stopped.IsRunning, Is.False, "not started yet");

            stopped.Start();
            Assert.That(stopped.IsRunning, Is.True);
            stopped.Stop();
            Assert.That(stopped.IsRunning, Is.False, "stopped");

            failed.Start();
            for (int i = 0; i < 50 && failed.IsRunning; i++)
                await Task.Delay(100);
            Assert.That(failed.IsRunning, Is.False, "a loop that ended on its own");
        }
        finally
        {
            stopped.Stop();
            failed.Stop();
            Cleanup(root);
        }
    }

    // A loop's first migration can fail: several loops racing to create the tables on a
    // fresh PostgreSQL database, or a database that is not up yet. Here a file stands where
    // the database's folder belongs when the loop starts, so its first migration fails. The
    // loop used to end there, silently, leaving a worker that looked alive and processed
    // nothing.
    [Test]
    public async Task ALoopWhoseFirstMigrationFails_StillProcessesOnceTheDatabaseIsThere()
    {
        string root = Path.Combine(Path.GetTempPath(), $"crystalcmd-queueprocessor-{Guid.NewGuid():N}");
        string dbDir = Path.Combine(root, "db");
        string connection = $"Data Source={Path.Combine(dbDir, "queue.db")};";
        string channel = "reports";
        WorkQueue Queue() => new WorkQueue(new WorkQueueSqlDefs(SqlType.Sqlite), SqlType.Sqlite, connection, channel,
            WorkQueue.DefaultLeaseMinutes);

        var processor = new QueueProcessor(NullLogger.Instance, channel, new FixedExporter(), new NoAnalyzer(),
            Queue, Path.Combine(root, "work"));
        Directory.CreateDirectory(root);
        File.WriteAllText(dbDir, "not a folder");
        try
        {
            processor.Start();
            await Task.Delay(500);

            File.Delete(dbDir);
            var queue = Queue();
            await queue.Migrate();
            string id = Guid.NewGuid().ToString();
            await queue.Enqueue(new QueueItem { Id = id, ReportTemplate = new byte[] { 0 }, Data = new Data() });

            WorkItemStatus status = WorkItemStatus.Unknown;
            for (int i = 0; i < 100 && status != WorkItemStatus.Completed; i++)
            {
                await Task.Delay(100);
                (_, status, _) = await queue.Get(id);
            }

            Assert.That(status, Is.EqualTo(WorkItemStatus.Completed), "the loop did not survive its failed first migration");
        }
        finally
        {
            processor.Stop();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
