using System.Diagnostics;

namespace WebApi.Contracts.Users;

public sealed class RegisterUserRequest
{
    // JSON can populate the request, but cannot serialize its credentials back out.
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Email { internal get; init; }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Password { internal get; init; }

    public override string ToString() => nameof(RegisterUserRequest);
}
