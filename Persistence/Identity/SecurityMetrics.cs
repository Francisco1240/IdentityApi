using System.Diagnostics.Metrics;

namespace Persistence.Identity;

public static class SecurityMetrics
{
    public const string MeterName = "IdentityApi.Security";
    private static readonly Meter Meter = new(MeterName);
    internal static readonly Counter<long> Replays = Meter.CreateCounter<long>("identity.security.totp.rejected_reuse");
    internal static readonly Histogram<double> AdminWait = Meter.CreateHistogram<double>("identity.security.admin.lock.wait", "s");
    internal static readonly Histogram<double> AdminHeld = Meter.CreateHistogram<double>("identity.security.admin.lock.held", "s");
}
