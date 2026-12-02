using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Majorsilence.CrystalCmd.WorkQueues;

namespace Majorsilence.CrystalCmd.V2.Tests.Monitoring;

/// <summary>Everything recorded on CrystalCmd's meter while it is alive, with its tags.</summary>
internal sealed class MeterRecorder : IDisposable
{
    private readonly MeterListener _listener = new();

    public MeterRecorder()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == RenderMetrics.MeterName)
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument.Name, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument.Name, value, tags));
        _listener.Start();
    }

    public ConcurrentQueue<(string Instrument, double Value, IReadOnlyDictionary<string, string> Tags)> Seen { get; } = new();

    /// <summary>Reads the observable instruments (the queue-depth gauge) now.</summary>
    public void Observe() => _listener.RecordObservableInstruments();

    public IEnumerable<(double Value, IReadOnlyDictionary<string, string> Tags)> Of(string instrument, params (string Key, string Value)[] tags) =>
        Seen.Where(m => m.Instrument == instrument
                        && tags.All(t => m.Tags.TryGetValue(t.Key, out var v) && v == t.Value))
            .Select(m => (m.Value, m.Tags));

    private void Record(string instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, string>();
        foreach (var tag in tags)
            copy[tag.Key] = tag.Value?.ToString() ?? "";
        Seen.Enqueue((instrument, value, copy));
    }

    public void Dispose() => _listener.Dispose();
}
