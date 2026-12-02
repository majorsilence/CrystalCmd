using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.Storage;
using Majorsilence.CrystalCmd.WorkQueues.V2;
using Microsoft.Extensions.Logging;

namespace Majorsilence.CrystalCmd.WorkQueues;

/// <summary>
/// Dequeues work items from one channel and runs each through a rendering backend: an
/// export when the item carries request data, an analysis when it does not. The backend
/// is whatever implements <see cref="IReportExporter"/> and <see cref="IReportAnalyzer"/>,
/// so the Crystal Reports worker (.NET Framework) and the Majorsilence.Crystal worker
/// (.NET) share this loop and differ only in what they are given.
/// </summary>
public class QueueProcessor
{
    private readonly ILogger _logger;
    private readonly IReportExporter _exporter;
    private readonly IReportAnalyzer _analyzer;
    private readonly Func<WorkQueue> _queueFactory;
    private readonly string _workingRoot;
    private readonly IFileStore? _store;
    private readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();
    private Task? _backgroundTask;

    /// <param name="queueFactory">Creates the queue for <paramref name="channel"/>; called once, when the loop starts.</param>
    /// <param name="workingRoot">Where each item's template is written while it is processed, under a folder named by its id.
    /// A v2 report's template and tables are downloaded here too, so it needs room for the largest report's data.</param>
    /// <param name="store">The file store v2 reports are kept in; null for a worker that renders v1 reports only.</param>
    public QueueProcessor(ILogger logger, string channel, IReportExporter exporter, IReportAnalyzer analyzer,
        Func<WorkQueue> queueFactory, string workingRoot, IFileStore? store = null)
    {
        _store = store;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _exporter = exporter ?? throw new ArgumentNullException(nameof(exporter));
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _queueFactory = queueFactory ?? throw new ArgumentNullException(nameof(queueFactory));
        _workingRoot = workingRoot ?? throw new ArgumentNullException(nameof(workingRoot));
        Backend = RenderMetrics.BackendForChannel(channel);
    }

    public string Channel { get; }

    /// <summary>
    /// The backend named on this loop's render metrics (<see cref="RenderMetrics"/>). Defaults
    /// from the channel; a worker on channels of its own choosing sets it.
    /// </summary>
    public string Backend { get; set; }

    /// <summary>
    /// True from <see cref="Start"/> until the loop ends. A loop that ends on its own has
    /// failed: the worker is up but this channel is no longer being served.
    /// </summary>
    public bool IsRunning => _backgroundTask != null && !_backgroundTask.IsCompleted;

    public void Start()
    {
        _backgroundTask = Task.Run(async () =>
        {
            try
            {
                await RunQueue();
            }
            catch (Exception ex)
            {
                // Nothing awaits this task until Stop, so a loop that ends this way would
                // otherwise end without a word while the worker looks alive.
                _logger.LogError(ex, "Queue processor ({Channel}) stopped", Channel);
                throw;
            }
        });
    }

    public void Stop()
    {
        _cancellationTokenSource.Cancel();
        try
        {
            // Bounded wait: RunQueue only observes cancellation between dequeues,
            // so an in-flight report could otherwise block service shutdown
            // indefinitely (the SCM only allows ~30s for OnStop).
            _backgroundTask?.Wait(TimeSpan.FromSeconds(25));
        }
        catch (AggregateException ex)
        {
            _logger.LogError(ex, "Error while stopping queue processor ({Channel})", Channel);
        }
    }

    public async Task RunQueue()
    {
        var queue = _queueFactory();
        if (!await MigrateUntilReady(queue))
            return;

        while (!_cancellationTokenSource.IsCancellationRequested)
        {
            bool processed = false;

            try
            {
                await queue.Dequeue(async (item) =>
                {
                    var payload = item.PayloadAsQueueItem;
                    string kind = KindOf(payload);
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    GeneratedReportPoco report;
                    try
                    {
                        report = await ProcessData(payload, queue);
                    }
                    catch
                    {
                        RenderMetrics.RecordRender(Backend, kind, succeeded: false, timer.Elapsed);
                        throw;
                    }
                    RenderMetrics.RecordRender(Backend, kind, succeeded: true, timer.Elapsed);
                    processed = true;
                    return report;
                });
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error processing queue item: {ex.Message}");
            }

            if (!processed)
            {
                // No items to process, wait a bit
                await Task.Delay(1000);
            }
        }
    }

    // As ProcessData decides: a stored (v2) report or one with data is rendered; a template
    // alone is analysed.
    private static string KindOf(QueueItem? item) =>
        item != null && (item.Data != null || item.Stored != null) ? RenderMetrics.ExportKind : RenderMetrics.AnalysisKind;

    // A worker starts one loop per core and every loop migrates. On a database the queue has
    // not been created in, their CREATE TABLE IF NOT EXISTS statements race, and PostgreSQL
    // fails all but one of them on a duplicate type. A database not reachable yet fails the
    // same way. Either is retried, so a loop that loses comes up a moment later instead of
    // ending; false only when the loop is stopped first.
    private async Task<bool> MigrateUntilReady(WorkQueue queue)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await queue.Migrate();
                return true;
            }
            catch (Exception ex) when (!_cancellationTokenSource.IsCancellationRequested)
            {
                _logger.LogWarning("Queue processor ({Channel}) could not prepare the work queue (attempt {Attempt}), retrying: {Message}",
                    Channel, attempt, ex.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt, 10)), _cancellationTokenSource.Token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    public async Task<GeneratedReportPoco> ProcessData(QueueItem item, WorkQueue? queue)
    {
        if (item.Stored != null)
            return await ProcessStored(item);

        string workingDir = Path.Combine(_workingRoot, item.Id);
        Directory.CreateDirectory(workingDir);
        string rptFile = Path.Combine(workingDir, $"{item.Id}.rpt");
        File.WriteAllBytes(rptFile, item.ReportTemplate);

        try
        {
            if (item.Data != null)
            {
                var output = _exporter.Export(rptFile, item.Data);
                return new GeneratedReportPoco
                {
                    Id = item.Id,
                    FileContent = output.Content,
                    Format = output.Extension,
                    Metadata = output.MediaType,
                    FileName = $"{item.Id}.{output.Extension}",
                    GeneratedUtc = DateTime.UtcNow
                };
            }

            var response = _analyzer.Analyze(rptFile);
            return new GeneratedReportPoco
            {
                Id = item.Id,
                GeneratedUtc = DateTime.UtcNow,
                FileName = $"{item.Id}_analysis.json",
                Format = "json",
                FileContent = System.Text.Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(response)),
                Metadata = "application/json"
            };
        }
        finally
        {
            // Clean up the uploaded .rpt on every path (export, analysis, or throw).
            try
            {
                Directory.Delete(workingDir, true);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error deleting working folder {workingDir}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Metadata of a generated report whose output is in the file store, not in its row:
    /// the v1 poll endpoint answers such an id by pointing at v2.
    /// </summary>
    public const string StoredMetadataPrefix = "v2-store;";

    /// <summary>
    /// A v2 report: download its template and table segments from the store, render from
    /// the files, upload the output and record the result. Rendering again after a retry
    /// is skipped when an earlier attempt already stored the result.
    /// </summary>
    private async Task<GeneratedReportPoco> ProcessStored(QueueItem item)
    {
        var store = _store ?? throw new CrystalCmdException(
            "This worker has no file store configured, so it cannot render v2 reports. Set Storage:Provider and Storage:ConnectionString as the API does.");
        if (_exporter is not IStreamingReportExporter streaming)
            throw new CrystalCmdException($"The {_exporter.GetType().Name} backend cannot render v2 reports.");

        string id = ReportStoreLayout.CheckId(item.Id);
        var existing = await ReportStoreLayout.ReadJsonAsync<StoredResult>(store, ReportStoreLayout.ResultKey(id));
        if (existing != null)
        {
            _logger.LogInformation("Report {Id}: already rendered by an earlier attempt; recording its result", id);
            return StoredPoco(id, existing);
        }

        var stored = item.Stored!;
        string workingDir = Path.Combine(_workingRoot, id);
        Directory.CreateDirectory(workingDir);
        try
        {
            string template = Path.Combine(workingDir, "template.rpt");
            await DownloadTo(store, id, stored.TemplateKey, template);

            var sources = new List<TableSource>();
            for (int t = 0; t < stored.Tables.Count; t++)
            {
                var table = stored.Tables[t];
                var folder = Path.Combine(workingDir, "tables", t.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Directory.CreateDirectory(folder);
                var paths = new List<string>();
                for (int n = 0; n < table.SegmentKeys.Count; n++)
                {
                    var path = Path.Combine(folder, n.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + ".arrow");
                    await DownloadTo(store, id, table.SegmentKeys[n], path);
                    paths.Add(path);
                }
                sources.Add(new TableSource(table.TableName, table.SubReportName, paths));
            }

            var outputDir = Path.Combine(workingDir, "output");
            Directory.CreateDirectory(outputDir);
            var started = DateTime.UtcNow;
            var export = streaming.ExportToFile(template, item.Data ?? new Data(), sources, Path.Combine(outputDir, "report"));
            _logger.LogInformation("Report {Id}: rendered {Tables} table(s) in {Seconds:F1}s", id, sources.Count, (DateTime.UtcNow - started).TotalSeconds);

            string fileName = "report." + export.Extension;
            long bytes;
            using (var output = new FileStream(export.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
            {
                bytes = output.Length;
                await store.UploadAsync(ReportStoreLayout.OutputKey(id, fileName), output);
            }

            var result = new StoredResult
            {
                FileName = fileName,
                Extension = export.Extension,
                MediaType = export.MediaType,
                Bytes = bytes,
                CompletedUtc = DateTime.UtcNow
            };
            // The result is written last: its presence means the output is complete.
            await ReportStoreLayout.WriteJsonAsync(store, ReportStoreLayout.ResultKey(id), result);

            // The tables are no longer needed; free the store's space now rather than at expiry.
            try
            {
                await store.DeletePrefixAsync(ReportStoreLayout.TablesPrefix(id));
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Report {Id}: could not delete its uploaded tables; they go at expiry: {Message}", id, ex.Message);
            }

            return StoredPoco(id, result);
        }
        finally
        {
            try
            {
                Directory.Delete(workingDir, true);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error deleting working folder {workingDir}: {ex.Message}");
            }
        }
    }

    private static async Task DownloadTo(IFileStore store, string id, string key, string path)
    {
        // The keys come from the queue row the API wrote; still, never read outside the report.
        if (!ReportStoreLayout.Belongs(id, key))
            throw new CrystalCmdException($"Report {id} names a file outside its own folder: '{key}'.");
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous);
        await store.DownloadAsync(key, file);
    }

    private static GeneratedReportPoco StoredPoco(string id, StoredResult result) => new GeneratedReportPoco
    {
        Id = id,
        // The output is in the store; the row records where and what.
        FileContent = Array.Empty<byte>(),
        FileName = result.FileName,
        Format = result.Extension,
        Metadata = StoredMetadataPrefix + result.MediaType,
        GeneratedUtc = result.CompletedUtc
    };
}
