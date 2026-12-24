using System.Text.Json.Serialization;
using System.Diagnostics;

namespace WebApi.Contracts.Users;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class RegisterUserRequest
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Email { internal get; init; }

    public override string ToString() => nameof(RegisterUserRequest);
}
