namespace Application.Abstractions.Identity;

public sealed class ReauthenticationOptions
{
    public const int MaximumMinutes = 5;
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(MaximumMinutes);
}
