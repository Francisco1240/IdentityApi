namespace WebApi.RateLimiting;

internal sealed class UserRequestLimits
{
    public int MaxConcurrentRequests { get; init; }
    public int MaxConcurrentRegistrations { get; init; }
    public int MaxConcurrentActivations { get; init; }
    public Window Register { get; init; } = new();
    public Window ResendConfirmation { get; init; } = new();
    public Window ActivateAccount { get; init; } = new();

    public bool IsValid() => MaxConcurrentRequests > 0 &&
        MaxConcurrentRegistrations > 0 && MaxConcurrentRegistrations <= MaxConcurrentRequests &&
        MaxConcurrentActivations > 0 && MaxConcurrentActivations <= MaxConcurrentRequests &&
        Register.IsValid() && ResendConfirmation.IsValid() && ActivateAccount.IsValid();

    internal sealed class Window
    {
        public int PermitLimit { get; init; }
        public int WindowMinutes { get; init; }

        // One segment per minute, with a bounded number of counters per IP.
        public bool IsValid() => PermitLimit > 0 && WindowMinutes is >= 1 and <= 1440;
    }
}
