using Majorsilence.CrystalCmd.WorkQueues;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Majorsilence.CrystalCmd.Monitoring;

/// <summary>
/// A worker's render check, read: the sample report rendered to a PDF on the last check, and
/// that check is recent. Reads <see cref="BackendHealthCheck"/>'s result; never renders.
/// </summary>
public sealed class RenderHealthCheck : IHealthCheck
{
    private readonly BackendHealthCheck _check;

    public RenderHealthCheck(BackendHealthCheck check)
    {
        _check = check ?? throw new ArgumentNullException(nameof(check));
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(Evaluate(BackendHealthCheck.IsHealthy, BackendHealthCheck.LastCheckedUtc,
            StaleAfter(_check.CheckInterval), DateTime.UtcNow));

    /// <summary>Three missed checks, plus time for a slow render of the sample.</summary>
    public static TimeSpan StaleAfter(TimeSpan checkInterval) => checkInterval * 3 + TimeSpan.FromSeconds(30);

    /// <summary>
    /// Unhealthy before the first check, when the last one did not produce a PDF, and when it
    /// is older than <paramref name="staleAfter"/>: the check has stopped, so its last result
    /// says nothing about the backend now.
    /// </summary>
    public static HealthCheckResult Evaluate(bool lastWasHealthy, DateTime? lastCheckedUtc, TimeSpan staleAfter, DateTime nowUtc)
    {
        if (lastCheckedUtc is not DateTime last)
            return HealthCheckResult.Unhealthy("The sample report has not been rendered yet.");
        var age = nowUtc - last;
        if (age > staleAfter)
            return HealthCheckResult.Unhealthy($"The sample report was last rendered {age.TotalSeconds:F0}s ago; the render check has stopped.");
        if (!lastWasHealthy)
            return HealthCheckResult.Unhealthy("The sample report did not render to a PDF on the last check.");
        return HealthCheckResult.Healthy("The sample report rendered to a PDF.");
    }
}

/// <summary>
/// Every queue loop the worker started is still running. A loop that ended on its own leaves
/// the process up and its channel unserved: requests on it wait until they time out.
/// </summary>
public sealed class QueueLoopsHealthCheck : IHealthCheck
{
    private readonly IReadOnlyList<QueueProcessor> _loops;

    public QueueLoopsHealthCheck(IReadOnlyList<QueueProcessor> loops)
    {
        _loops = loops ?? throw new ArgumentNullException(nameof(loops));
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(Evaluate(_loops.Select(loop => (loop.Channel, loop.IsRunning))));

    public static HealthCheckResult Evaluate(IEnumerable<(string Channel, bool Running)> loops)
    {
        var all = loops.ToList();
        if (all.Count == 0)
            return HealthCheckResult.Unhealthy("The worker runs no queue loops.");
        var stopped = all.Where(loop => !loop.Running).Select(loop => loop.Channel).Distinct().ToList();
        return stopped.Count == 0
            ? HealthCheckResult.Healthy($"{all.Count} queue loop(s) running.")
            : HealthCheckResult.Unhealthy("The queue loop has stopped on " + string.Join(", ", stopped) + ".");
    }
}
