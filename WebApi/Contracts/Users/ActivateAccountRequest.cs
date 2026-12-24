using System.Diagnostics;

namespace WebApi.Contracts.Users;

public sealed class ActivateAccountRequest
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public Guid UserId { internal get; init; }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Code { internal get; init; }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Password { internal get; init; }

    public override string ToString() => nameof(ActivateAccountRequest);
}
