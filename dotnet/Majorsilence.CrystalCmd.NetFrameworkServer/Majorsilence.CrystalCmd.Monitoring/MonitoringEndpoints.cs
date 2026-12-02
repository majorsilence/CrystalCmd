using System.Globalization;
using Majorsilence.CrystalCmd.WorkQueues;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace Majorsilence.CrystalCmd.Monitoring;

/// <summary>
/// The health endpoints and the metrics export that the server and the RptEngine worker share.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>/healthz/live</c> runs no check: a process that answers is alive. A dependency that
/// is down is no reason to restart it, since a restart does not bring the dependency back.</item>
/// <item><c>/healthz/ready</c> and <c>/healthz</c> run every check tagged <see cref="ReadyTag"/>:
/// 200 when all pass, 503 when any fails. The checks read state that is kept current in the
/// background, so a probe never waits on a database or a render.</item>
/// <item><c>/metrics</c> is served only on <c>Metrics:Port</c>, ahead of the rest of the
/// pipeline, so it needs no credentials and is not on the port an ingress publishes.</item>
/// </list>
/// All of them are anonymous, so none of them writes anything but the status.
/// </remarks>
public static class MonitoringEndpoints
{
    public const string LivePath = "/healthz/live";
    public const string ReadyPath = "/healthz/ready";
    public const string HealthPath = "/healthz";
    public const string MetricsPath = "/metrics";

    /// <summary>The tag on every check readiness runs.</summary>
    public const string ReadyTag = "ready";

    /// <summary>The port <c>/metrics</c> is served on. Unset, no metrics are exported.</summary>
    public const string MetricsPortSetting = "Metrics:Port";

    /// <summary>
    /// A port setting: null when unset or blank. A value that is not a port from 1 to 65535
    /// stops the process here rather than being ignored.
    /// </summary>
    public static int? ReadPort(IConfiguration configuration, string key)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535)
            return port;
        throw new InvalidOperationException($"{key} must be a TCP port from 1 to 65535; it is '{raw}'.");
    }

    /// <summary>
    /// Collects CrystalCmd's meter (<see cref="RenderMetrics.MeterName"/>), ASP.NET Core's
    /// request metrics and the runtime's with OpenTelemetry, for Prometheus to scrape on
    /// <paramref name="metricsPort"/>. Does nothing when the port is null.
    /// </summary>
    public static IServiceCollection AddCrystalCmdMetrics(this IServiceCollection services, string serviceName, int? metricsPort)
    {
        if (metricsPort == null)
            return services;

        var version = typeof(MonitoringEndpoints).Assembly.GetName().Version?.ToString(3);
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName, serviceVersion: version))
            .WithMetrics(metrics => metrics
                .AddMeter(RenderMetrics.MeterName)
                .AddMeter("Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Server.Kestrel", "System.Runtime")
                .AddPrometheusExporter());
        return services;
    }

    /// <summary>
    /// Answers <c>GET /metrics</c> on <paramref name="metricsPort"/>. Call it first, before
    /// authentication and HTTPS redirection, so neither can touch a scrape. The split is on the
    /// port the connection arrived on, not the Host header, which the client chooses; on any
    /// other port <c>/metrics</c> falls through to the app, which has no such route.
    /// </summary>
    public static IApplicationBuilder UseCrystalCmdMetricsPort(this IApplicationBuilder app, int? metricsPort)
    {
        if (metricsPort is int port)
        {
            app.UseOpenTelemetryPrometheusScrapingEndpoint(context =>
                context.Connection.LocalPort == port
                && string.Equals(context.Request.Path.Value, MetricsPath, StringComparison.OrdinalIgnoreCase));
        }
        return app;
    }

    /// <summary>Maps <c>/healthz/live</c>, <c>/healthz/ready</c> and <c>/healthz</c>, anonymous.</summary>
    public static IEndpointRouteBuilder MapCrystalCmdHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHealthChecks(LivePath, new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();

        var ready = new HealthCheckOptions { Predicate = check => check.Tags.Contains(ReadyTag) };
        endpoints.MapHealthChecks(ReadyPath, ready).AllowAnonymous();
        endpoints.MapHealthChecks(HealthPath, ready).AllowAnonymous();
        return endpoints;
    }

    /// <summary>
    /// Logs a warning once the server has started if it listens on no address with the metrics
    /// port. Code cannot add the listener itself: a Kestrel endpoint configured in code replaces
    /// the addresses an operator configured (<c>ASPNETCORE_URLS</c>) instead of adding to them.
    /// </summary>
    public static void WarnIfMetricsPortNotBound(this WebApplication app, int? metricsPort)
    {
        if (metricsPort is not int port)
            return;

        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var addresses = app.Services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses;
            if (addresses == null || addresses.Count == 0)
                return;
            if (addresses.Any(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Port == port))
                return;
            app.Logger.LogWarning(
                "{Setting} is {Port}, but the server listens on {Addresses}, so /metrics is not served. " +
                "Add the port to the server's addresses, for example ASPNETCORE_URLS=http://+:5000;http://+:{Port}",
                MetricsPortSetting, port, string.Join(", ", addresses), port);
        });
    }
}
