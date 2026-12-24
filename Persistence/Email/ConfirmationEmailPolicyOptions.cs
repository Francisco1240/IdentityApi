using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Persistence.Email;

public sealed class ConfirmationEmailPolicyOptions
{
    public TimeSpan RecoveryCooldown { get; init; } = TimeSpan.FromMinutes(5);
    public int RecoveryHourlyLimit { get; init; } = 3;
    public int RecoveryDailyLimit { get; init; } = 5;
    public int EmailChangeHourlyLimit { get; init; } = 3;
    public int MaxAttemptsPerJob { get; init; } = 3;
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(15);
    public int JitterPercentage { get; init; } = 20;
    public TimeSpan RecipientCooldown { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan UnknownDeliveryCooldown { get; init; } = TimeSpan.FromMinutes(5);
    public int RecipientHourlyLimit { get; init; } = 5;
    public int RecipientDailyLimit { get; init; } = 10;
    public int GlobalMinuteLimit { get; init; } = 30;
    public int GlobalHourlyLimit { get; init; } = 300;
    public int GlobalDailyLimit { get; init; } = 1000;
    public int MaxActiveJobs { get; init; } = 5000;
    public int CompletedJobRetentionDays { get; init; } = 7;
    public int FailedJobRetentionDays { get; init; } = 14;
    public int AttemptRetentionHours { get; init; } = 48;
    public int CleanupBatchSize { get; init; } = 500;
    public TimeSpan CleanupInterval { get; init; } = TimeSpan.FromHours(1);

    internal TimeSpan RecoveryWindow => ConfirmationEmailJobProcessor.MaximumLease + CleanupInterval;

    [JsonIgnore, DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string RecipientHashKey { get; init; } = string.Empty;

    internal bool HasValidKey()
    {
        if (string.IsNullOrWhiteSpace(RecipientHashKey))
            return false;

        try
        {
            var bytes = Convert.FromBase64String(RecipientHashKey);
            CryptographicOperations.ZeroMemory(bytes);
            return bytes.Length >= 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // Keep retention cutoffs representable even when calculated from the Unix epoch.
    private static readonly int MaxRetentionDays = DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber;

    internal bool IsValid() =>
        RecoveryCooldown > TimeSpan.Zero && RecoveryCooldown.TotalHours < AttemptRetentionHours &&
        RecoveryHourlyLimit > 0 && RecoveryDailyLimit >= RecoveryHourlyLimit && EmailChangeHourlyLimit > 0 &&
        MaxAttemptsPerJob is >= 1 and <= short.MaxValue &&
        JitterPercentage is >= 0 and <= 100 &&
        RecipientCooldown > TimeSpan.Zero && UnknownDeliveryCooldown >= RecipientCooldown &&
        InitialRetryDelay >= RecipientCooldown && MaxRetryDelay >= InitialRetryDelay &&
        RecipientHourlyLimit > 0 && RecipientDailyLimit >= RecipientHourlyLimit &&
        GlobalMinuteLimit > 0 && GlobalHourlyLimit >= GlobalMinuteLimit && GlobalDailyLimit >= GlobalHourlyLimit &&
        MaxActiveJobs > 0 && CompletedJobRetentionDays > 0 && CompletedJobRetentionDays <= MaxRetentionDays &&
        FailedJobRetentionDays > 0 && FailedJobRetentionDays <= MaxRetentionDays &&
        AttemptRetentionHours > 24 && AttemptRetentionHours <= MaxRetentionDays * 24 &&
        AttemptRetentionHours > UnknownDeliveryCooldown.TotalHours &&
        CleanupBatchSize > 0 && CleanupInterval.TotalMilliseconds is >= 1 and <= uint.MaxValue - 1;
}
