using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Majorsilence.CrystalCmd.Monitoring;

/// <summary>
/// The server's readiness: the work queue database answered the monitor's last sample, and
/// that sample is recent. The server reaches its workers only through that database, so
/// without it every request fails. Reads the sample; never queries.
/// </summary>
public sealed class QueueHealthCheck : IHealthCheck
{
    private readonly QueueMonitor _monitor;

    public QueueHealthCheck(QueueMonitor monitor)
    {
        _monitor = monitor;
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(Evaluate(_monitor.Last, _monitor.StaleAfter, DateTime.UtcNow));

    /// <summary>
    /// Unhealthy before the first sample, when the last one failed, and when it is older than
    /// <paramref name="staleAfter"/>: an old success says nothing about the database now.
    /// </summary>
    public static HealthCheckResult Evaluate(QueueSample? last, TimeSpan staleAfter, DateTime nowUtc)
    {
        if (last == null)
            return HealthCheckResult.Unhealthy("The work queue has not been sampled yet.");
        var age = nowUtc - last.TakenUtc;
        if (age > staleAfter)
            return HealthCheckResult.Unhealthy($"The work queue was last sampled {age.TotalSeconds:F0}s ago; sampling has stopped.");
        if (!last.Ok)
            return HealthCheckResult.Unhealthy($"The work queue database could not be queried ({last.ErrorType}).");
        return HealthCheckResult.Healthy("The work queue database answered.");
    }
}
