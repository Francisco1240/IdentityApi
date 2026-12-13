using Application.Abstractions.Messaging;
using System.Diagnostics;
using System.Text.Json.Serialization;

namespace Application.Users.RegisterUser;

public sealed class RegisterUserCommand(string? email, string? password) : ICommand<RegisterUserResponse>
{
    public string? Email { get; } = email;

    [JsonIgnore, DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Password { get; } = password;

    public override string ToString() => nameof(RegisterUserCommand);
}
