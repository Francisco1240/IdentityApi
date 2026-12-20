using System.Diagnostics.Metrics;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;

namespace Persistence.Email;

public static class ConfirmationEmailMetrics
{
    public const string MeterName = "IdentityApi.Activation";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Scheduling = Meter.CreateCounter<long>("identity.activation.scheduling");
    internal static readonly Counter<long> Jobs = Meter.CreateCounter<long>("identity.activation.jobs");
    internal static readonly Histogram<double> Processing = Meter.CreateHistogram<double>("identity.activation.processing", "s");
    private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("identity.activation.attempts");
    private static readonly Counter<long> Retries = Meter.CreateCounter<long>("identity.activation.retries");
    private static readonly Gauge<long> Active = Meter.CreateGauge<long>("identity.activation.queue.active");
    private static readonly Gauge<double> Occupancy = Meter.CreateGauge<double>("identity.activation.queue.occupancy", "1");
    private static readonly Gauge<double> Oldest = Meter.CreateGauge<double>("identity.activation.queue.oldest_pending", "s");
    private static readonly Counter<long> Deleted = Meter.CreateCounter<long>("identity.activation.cleanup.deleted");
    private static readonly Histogram<double> Cleanup = Meter.CreateHistogram<double>("identity.activation.cleanup.duration", "s");

    internal static void RecordScheduling(string operation, string outcome) =>
        Scheduling.Add(1, new("operation", operation), new("outcome", outcome));

    internal static void Authorized() => Attempts.Add(1, new("outcome", "authorized"), new("reason", "none"));

    internal static void Completed(Outcome outcome, bool recovered = false, int count = 1)
    {
        var (result, reason) = outcome switch
        {
            Outcome.Accepted => ("accepted", "none"),
            Outcome.ConnectionFailed => ("failed", "connection"),
            Outcome.TransientFailure => ("failed", "transient"),
            Outcome.PermanentFailure => ("failed", "permanent"),
            Outcome.AuthenticationFailed => ("failed", "authentication"),
            Outcome.DeliveryUnknown => ("unknown", recovered ? "recovery" : "smtp"),
            _ => (null, null)
        };
        if (result is not null)
            Attempts.Add(count, new("outcome", result), new("reason", reason));
    }

    internal static void Retry(bool exhausted) =>
        Retries.Add(1, new KeyValuePair<string, object?>("outcome", exhausted ? "exhausted" : "scheduled"));

    internal static bool QueueEnabled => Active.Enabled || Occupancy.Enabled || Oldest.Enabled;

    internal static void Queue(long active, int capacity, double oldestSeconds)
    {
        Active.Record(active);
        Occupancy.Record((double)active / capacity);
        Oldest.Record(oldestSeconds);
    }

    internal static void Removed(int count, bool attempts)
    {
        if (count > 0)
            Deleted.Add(count, new KeyValuePair<string, object?>("table", attempts ? "attempts" : "jobs"));
    }

    public static void CleanupFinished(TimeSpan elapsed, bool succeeded) =>
        Cleanup.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("outcome", succeeded ? "success" : "failed"));
}
