using System.Diagnostics.Metrics;
using System.Security.Cryptography.X509Certificates;
using Persistence.Identity;

namespace WebApi.Observability;

// Snapshot only dates from the credentials actually loaded by this host.
internal sealed class DeploymentMetrics
{
    private readonly Dictionary<string, DateTimeOffset> expirations = [];

    internal void Track(string slot, X509Certificate2 certificate) =>
        expirations[slot] = certificate.NotAfter.ToUniversalTime();

    internal void Observe(IServiceProvider services, DateTimeOffset? published)
    {
        var meter = services.GetRequiredService<IMeterFactory>().Create(SecurityMetrics.MeterName);
        var clock = services.GetRequiredService<TimeProvider>();
        if (published is { } date)
            meter.CreateObservableGauge("identity.security.password_catalog.age",
                () => (clock.GetUtcNow() - date).TotalSeconds, "s");

        if (expirations.Count > 0)
            meter.CreateObservableGauge("identity.security.certificate.remaining", Remaining, "s");

        IEnumerable<Measurement<double>> Remaining()
        {
            var now = clock.GetUtcNow();
            foreach (var (slot, expiry) in expirations)
                yield return new Measurement<double>((expiry - now).TotalSeconds,
                    new KeyValuePair<string, object?>("slot", slot));
        }
    }
}
