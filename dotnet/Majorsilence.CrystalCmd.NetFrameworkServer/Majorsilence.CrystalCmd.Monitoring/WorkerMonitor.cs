using Majorsilence.CrystalCmd.WorkQueues;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Majorsilence.CrystalCmd.Monitoring;

/// <summary>
/// A queue worker has no HTTP pipeline of its own, so its health and metrics get a small
/// listener: <c>/healthz/live</c>, <c>/healthz/ready</c> and <c>/healthz</c> on
/// <c>Health:Port</c>, and <c>/metrics</c> on <c>Metrics:Port</c> (the two may be the same).
/// </summary>
public static class WorkerMonitor
{
    /// <summary>The port the health endpoints are served on.</summary>
    public const string HealthPortSetting = "Health:Port";

    /// <summary>
    /// Builds the listener, not started; null when neither port is set, and then the worker
    /// listens on nothing, as before. Readiness is the render check and the queue loops.
    /// </summary>
    public static WebApplication? Build(IConfiguration configuration, string serviceName,
        BackendHealthCheck renderCheck, IReadOnlyList<QueueProcessor> loops)
    {
        int? healthPort = MonitoringEndpoints.ReadPort(configuration, HealthPortSetting);
        int? metricsPort = MonitoringEndpoints.ReadPort(configuration, MonitoringEndpoints.MetricsPortSetting);
        if (healthPort == null && metricsPort == null)
            return null;

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = serviceName,
            ContentRootPath = AppContext.BaseDirectory
        });
        // This listener serves only these ports, so it names them itself; that replaces any
        // address the environment configures for an app (ASPNETCORE_HTTP_PORTS in the image).
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (healthPort is int health)
                kestrel.ListenAnyIP(health);
            if (metricsPort is int metrics && metrics != healthPort)
                kestrel.ListenAnyIP(metrics);
        });
        // A line per probe every few seconds is noise; startup and failures still show.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        builder.Services.AddHealthChecks()
            .AddCheck("render", new RenderHealthCheck(renderCheck), tags: new[] { MonitoringEndpoints.ReadyTag })
            .AddCheck("queue-loops", new QueueLoopsHealthCheck(loops), tags: new[] { MonitoringEndpoints.ReadyTag });
        builder.Services.AddCrystalCmdMetrics(serviceName, metricsPort);

        var app = builder.Build();
        app.UseCrystalCmdMetricsPort(metricsPort);
        if (healthPort != null)
            app.MapCrystalCmdHealthChecks();
        return app;
    }
}
