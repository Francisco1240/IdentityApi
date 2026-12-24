using System.Diagnostics;

namespace WebApi.Contracts.Users;

public sealed class ResendEmailConfirmationRequest
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Email { internal get; init; }

    public override string ToString() => nameof(ResendEmailConfirmationRequest);
}
