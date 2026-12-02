using System.Diagnostics.Metrics;
using System.Globalization;
using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.WorkQueues;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Majorsilence.CrystalCmd.Monitoring;

/// <summary>
/// Samples the work queue on a timer: how many items wait, and how many are being rendered, on
/// each channel. A sample is one query, so a sample that succeeds is also evidence the queue
/// database works, which is what the server's readiness reads (<see cref="QueueHealthCheck"/>).
/// The counts are the <c>crystalcmd.queue.depth</c> gauge.
/// </summary>
/// <remarks>
/// Neither a probe nor a scrape touches the database; both read the last sample. So a
/// database that hangs makes readiness fail once the sample goes stale, instead of making
/// every probe hang with it, and the number of probes and scrapes never adds load.
/// </remarks>
public sealed class QueueMonitor : BackgroundService
{
    /// <summary>Seconds between samples.</summary>
    public const string IntervalSetting = "Health:QueueSampleSeconds";

    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(15);

    /// <summary>The channel name the monitor's connections carry, so they can be told apart in the database.</summary>
    public const string ConnectionChannel = "monitor";

    // Reported as 0 when the queue has none, so a dashboard shows an empty queue rather than a gap.
    private static readonly string[] KnownChannels =
    {
        QueueChannels.CrystalReports, QueueChannels.CrystalAnalyzer,
        QueueChannels.RptEngineReports, QueueChannels.RptEngineAnalyzer
    };

    private readonly Func<WorkQueue> _queueFactory;
    private readonly ILogger _logger;
    private readonly Meter _meter;
    private volatile QueueSample? _last;

    public QueueMonitor(Func<WorkQueue> queueFactory, TimeSpan interval, ILogger logger, IMeterFactory meterFactory)
    {
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval), "The sample interval must be positive.");
        _queueFactory = queueFactory ?? throw new ArgumentNullException(nameof(queueFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Interval = interval;

        _meter = meterFactory.Create(RenderMetrics.MeterName);
        _meter.CreateObservableGauge("crystalcmd.queue.depth", ObserveDepth, "{item}",
            "Items waiting (pending) and being rendered (processing) on each work-queue channel, as of the last sample.");
    }

    public TimeSpan Interval { get; }

    /// <summary>
    /// A sample older than this means sampling has stopped, or its query is hanging past the
    /// connection and command timeouts. Either way nothing is known about the queue.
    /// </summary>
    public TimeSpan StaleAfter => Interval * 3 + TimeSpan.FromSeconds(30);

    /// <summary>The last sample; null before the first finishes.</summary>
    public QueueSample? Last => _last;

    public static TimeSpan ReadInterval(IConfiguration configuration)
    {
        var raw = configuration[IntervalSetting];
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultInterval;
        if (int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            return TimeSpan.FromSeconds(seconds);
        throw new InvalidOperationException($"{IntervalSetting} must be a whole number of seconds above 0; it is '{raw}'.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var queue = _queueFactory();
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                await SampleOnceAsync(queue, stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Takes one sample now. Never throws for a database error; the sample records it.</summary>
    public async Task SampleOnceAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        QueueSample sample;
        try
        {
            var depth = await queue.GetDepth(cancellationToken);
            sample = QueueSample.Succeeded(DateTime.UtcNow, depth);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Logged when it starts failing, not on every sample while it stays down.
            if (_last is not { Ok: false })
                _logger.LogWarning(ex, "The work queue database could not be queried; the server reports not ready until it can");
            sample = QueueSample.Failed(DateTime.UtcNow, ex.GetType().Name);
        }

        if (sample.Ok && _last is { Ok: false })
            _logger.LogInformation("The work queue database answers again");
        _last = sample;
    }

    private IEnumerable<Measurement<long>> ObserveDepth()
    {
        // Unknown is reported as nothing, never as an empty queue.
        var last = _last;
        if (last is not { Ok: true })
            yield break;

        var counts = new Dictionary<(string Channel, WorkItemStatus Status), long>();
        foreach (var channel in KnownChannels)
        {
            counts[(channel, WorkItemStatus.Pending)] = 0;
            counts[(channel, WorkItemStatus.Processing)] = 0;
        }
        foreach (var row in last.Depth)
            counts[(row.Channel, row.Status)] = row.Items;

        foreach (var ((channel, status), items) in counts)
        {
            yield return new Measurement<long>(items,
                new KeyValuePair<string, object?>("channel", channel),
                new KeyValuePair<string, object?>("status", status == WorkItemStatus.Pending ? "pending" : "processing"));
        }
    }

    public override void Dispose()
    {
        _meter.Dispose();
        base.Dispose();
    }
}

/// <summary>One sample of the work queue.</summary>
public sealed class QueueSample
{
    private QueueSample(DateTime takenUtc, bool ok, string? errorType, IReadOnlyList<QueueDepth> depth)
    {
        TakenUtc = takenUtc;
        Ok = ok;
        ErrorType = errorType;
        Depth = depth;
    }

    public DateTime TakenUtc { get; }

    /// <summary>The database answered the depth query.</summary>
    public bool Ok { get; }

    /// <summary>The exception's type name when it did not; never its message, which can name servers and databases.</summary>
    public string? ErrorType { get; }

    public IReadOnlyList<QueueDepth> Depth { get; }

    public static QueueSample Succeeded(DateTime takenUtc, IReadOnlyList<QueueDepth> depth) =>
        new QueueSample(takenUtc, true, null, depth);

    public static QueueSample Failed(DateTime takenUtc, string errorType) =>
        new QueueSample(takenUtc, false, errorType, Array.Empty<QueueDepth>());
}

public static class QueueMonitorServiceCollectionExtensions
{
    /// <summary>
    /// Samples the work queue in the background and makes readiness depend on it: the
    /// <c>work-queue</c> check, tagged <see cref="MonitoringEndpoints.ReadyTag"/>.
    /// </summary>
    public static IServiceCollection AddCrystalCmdQueueMonitor(this IServiceCollection services, IConfiguration configuration)
    {
        var interval = QueueMonitor.ReadInterval(configuration);
        services.AddSingleton(provider => new QueueMonitor(
            () => WorkQueue.CreateDefault(QueueMonitor.ConnectionChannel, configuration),
            interval,
            provider.GetRequiredService<ILogger<QueueMonitor>>(),
            provider.GetRequiredService<IMeterFactory>()));
        services.AddHostedService(provider => provider.GetRequiredService<QueueMonitor>());
        services.AddHealthChecks().AddCheck<QueueHealthCheck>("work-queue", tags: new[] { MonitoringEndpoints.ReadyTag });
        return services;
    }
}
