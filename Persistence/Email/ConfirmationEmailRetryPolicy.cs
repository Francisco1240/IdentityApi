using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;

namespace Persistence.Email;

public static class ConfirmationEmailRetryPolicy
{
    public static TimeSpan? GetDelay(ConfirmationEmailPolicyOptions policy, Outcome outcome, int attempts)
    {
        if (outcome is not (Outcome.ConnectionFailed or Outcome.TransientFailure) ||
            attempts < 1 || attempts >= policy.MaxAttemptsPerJob)
            return null;

        // Saturate before doubling, including for very large configured attempt limits.
        var ticks = policy.InitialRetryDelay.Ticks;
        var cap = policy.MaxRetryDelay.Ticks;
        for (var i = 1; i < attempts && ticks < cap; i++)
            ticks += Math.Min(ticks, cap - ticks);

        // Sample inside the permitted interval so jitter still spreads retries at the cap.
        var spread = (long)(ticks * (decimal)policy.JitterPercentage / 100);
        var lower = Math.Max(policy.RecipientCooldown.Ticks, ticks - spread);
        var upper = ticks + Math.Min(spread, cap - ticks);
        return TimeSpan.FromTicks(Random.Shared.NextInt64(lower, upper));
    }
}
