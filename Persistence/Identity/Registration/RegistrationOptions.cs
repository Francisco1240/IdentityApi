namespace Persistence.Identity;

public sealed class RegistrationOptions
{
    public int LifetimeDays { get; init; } = 7;
    public int CleanupIntervalHours { get; init; } = 24;
    public int CleanupBatchSize { get; init; } = 100;
}
