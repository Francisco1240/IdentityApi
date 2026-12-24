using Persistence.Email;

namespace WebApi.Email;

public sealed class ConfirmationEmailWorkerOptions
{
    public TimeSpan PollingInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan ErrorDelay { get; init; } = TimeSpan.FromSeconds(10);

    public bool IsValid() =>
        PollingInterval >= TimeSpan.FromSeconds(1) && PollingInterval <= TimeSpan.FromMinutes(1) &&
        ErrorDelay >= TimeSpan.FromSeconds(1) && ErrorDelay <= TimeSpan.FromMinutes(5) &&
        LeaseDuration >= ConfirmationEmailJobProcessor.MinimumLease &&
        LeaseDuration <= ConfirmationEmailJobProcessor.MaximumLease;
}
