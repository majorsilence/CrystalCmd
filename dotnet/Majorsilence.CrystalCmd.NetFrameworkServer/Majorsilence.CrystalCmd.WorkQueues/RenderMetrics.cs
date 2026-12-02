using System.Diagnostics;
using System.Diagnostics.Metrics;
using Majorsilence.CrystalCmd.Common;

namespace Majorsilence.CrystalCmd.WorkQueues;

/// <summary>
/// CrystalCmd's own metrics, on the <see cref="MeterName"/> meter: what the server routes to
/// each backend, and what each worker renders and how long it takes. Recording costs next to
/// nothing until something collects the meter (OpenTelemetry, dotnet-counters).
/// </summary>
/// <remarks>
/// Every tag value comes from a small fixed set: a backend, a kind, an outcome. Never put a
/// report name, an id, a user or a message in a tag; each distinct value is a separate time
/// series in whatever stores them.
/// </remarks>
public static class RenderMetrics
{
    /// <summary>The meter to collect, for example with OpenTelemetry's <c>AddMeter</c>.</summary>
    public const string MeterName = "Majorsilence.CrystalCmd";

    public const string BackendTag = "backend";
    public const string KindTag = "kind";
    public const string OutcomeTag = "outcome";

    /// <summary>A report rendered to a file.</summary>
    public const string ExportKind = "export";

    /// <summary>A template analysed, with no data.</summary>
    public const string AnalysisKind = "analysis";

    public const string SuccessOutcome = "success";
    public const string FailureOutcome = "failure";

    /// <summary>A channel neither backend's default channels match.</summary>
    public const string UnknownBackend = "unknown";

    private static readonly Meter Meter = new Meter(MeterName);

    private static readonly Counter<long> Routed = Meter.CreateCounter<long>(
        "crystalcmd.reports.routed", "{report}",
        "Requests the server put on a backend's queue, by backend and kind.");

    private static readonly Counter<long> Renders = Meter.CreateCounter<long>(
        "crystalcmd.renders", "{render}",
        "Reports rendered and templates analysed by a worker, by backend, kind and outcome.");

    // Renders run from well under a second to several minutes, so the buckets span that
    // rather than the millisecond defaults.
    private static readonly Histogram<double> RenderDuration = Meter.CreateHistogram<double>(
        "crystalcmd.render.duration", "s",
        "How long a worker took to render a report or analyse a template.",
        tags: null,
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = new[] { 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600 }
        });

    /// <summary>The server sent a request to <paramref name="backend"/>'s queue.</summary>
    public static void RecordRouted(RenderBackend backend, string kind)
    {
        Routed.Add(1,
            new KeyValuePair<string, object?>(BackendTag, backend.ToString()),
            new KeyValuePair<string, object?>(KindTag, kind));
    }

    /// <summary>A worker finished rendering or analysing one queue item.</summary>
    public static void RecordRender(string backend, string kind, bool succeeded, TimeSpan elapsed)
    {
        var tags = new TagList
        {
            { BackendTag, backend },
            { KindTag, kind },
            { OutcomeTag, succeeded ? SuccessOutcome : FailureOutcome }
        };
        Renders.Add(1, tags);
        RenderDuration.Record(elapsed.TotalSeconds, tags);
    }

    /// <summary>
    /// The backend whose worker consumes <paramref name="channel"/> by default:
    /// <see cref="RenderBackend.Crystal"/> for the <c>crystal-</c> channels and
    /// <see cref="RenderBackend.RptEngine"/> for the <c>rptengine-</c> ones.
    /// </summary>
    public static string BackendForChannel(string channel)
    {
        if (channel.StartsWith("rptengine-", StringComparison.OrdinalIgnoreCase))
            return nameof(RenderBackend.RptEngine);
        if (channel.StartsWith("crystal-", StringComparison.OrdinalIgnoreCase))
            return nameof(RenderBackend.Crystal);
        return UnknownBackend;
    }
}
