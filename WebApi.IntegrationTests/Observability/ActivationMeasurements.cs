using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Persistence.Email;
using Persistence.Identity;

namespace WebApi.IntegrationTests.Observability;

internal sealed class ActivationMeasurements : IDisposable
{
    private readonly MeterListener listener = new();
    private readonly Activity activity = new Activity("activation-test").Start();
    private readonly ConcurrentQueue<(string Name, double Value, string[] Tags)> values = new();

    public ActivationMeasurements(IServiceProvider? host = null)
    {
        var local = host?.GetRequiredService<IMeterFactory>().Create(SecurityMetrics.MeterName);
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (local != null ? instrument.Meter == local :
                !instrument.IsObservable && instrument.Meter.Name is ConfirmationEmailMetrics.MeterName or SecurityMetrics.MeterName)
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
        values.Enqueue((instrument.Name, value, tags.ToArray().Select(t => $"{t.Key}={t.Value}")
            .Order(StringComparer.Ordinal).ToArray()));
    }

    public double Sum(string name, params string[] exactTags)
    {
        var expected = exactTags.Order(StringComparer.Ordinal).ToArray();
        return values.Where(v => v.Name == "identity.activation." + name &&
                (expected.Length == 0 || v.Tags.SequenceEqual(expected)))
            .Sum(v => v.Value);
    }

    public double Gauge(string name) =>
        values.Single(v => v.Name == "identity.activation.queue." + name && v.Tags.Length == 0).Value;

    public double Security(string name, params string[] tags) =>
        values.Single(v => v.Name == "identity.security." + name && v.Tags.SequenceEqual(tags)).Value;

    public void ObserveDeployment() => listener.RecordObservableInstruments();

    public void Dispose()
    {
        listener.Dispose();
        activity.Dispose();
    }
}
