using Application.Abstractions.Messaging;
using System.Diagnostics;
using System.Text.Json.Serialization;

namespace Application.Users.RegisterUser;

public sealed class RegisterUserCommand(string? email) : ICommand<RegisterUserResponse>
{
    [JsonIgnore, DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal string? Email { get; } = email;

    public override string ToString() => nameof(RegisterUserCommand);
}
