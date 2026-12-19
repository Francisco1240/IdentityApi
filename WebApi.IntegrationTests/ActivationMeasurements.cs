using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Persistence.Email;

namespace WebApi.IntegrationTests;

internal sealed class ActivationMeasurements : IDisposable
{
    private readonly MeterListener listener = new();
    private readonly Activity activity = new Activity("activation-test").Start();
    private readonly ConcurrentQueue<(string Name, double Value, string Tags)> values = new();

    public ActivationMeasurements()
    {
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == ConfirmationEmailMetrics.MeterName)
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Capture(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Capture(instrument, value, tags));
        listener.Start();
    }

    private void Capture(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        // The meter is shared. Only inspect measurements from this async test flow.
        if (Activity.Current != activity)
            return;
        values.Enqueue((instrument.Name, value, string.Join(",", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))));
    }

    public double Sum(string name, string? exactTags = null) =>
        values.Where(v => v.Name == "identity.activation." + name && (exactTags is null || v.Tags == exactTags))
            .Sum(v => v.Value);

    public double Gauge(string name) =>
        values.Single(v => v.Name == "identity.activation.queue." + name && v.Tags.Length == 0).Value;

    public void Dispose()
    {
        listener.Dispose();
        activity.Dispose();
    }
}
