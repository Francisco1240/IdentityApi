using System.Diagnostics;
using System.Text.Json.Serialization;
using Application.Abstractions.Messaging;

namespace Application.Users.ActivateAccount;

public sealed class ActivateAccountCommand(Guid userId, string? code, string? password) : ICommand
{
    [JsonIgnore, DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal Guid UserId { get; } = userId;

    // Keep the code out of public properties inspected by structured loggers.
    [JsonIgnore, DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal string? Code { get; } = code;

    [JsonIgnore, DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal string? Password { get; } = password;

    public override string ToString() => nameof(ActivateAccountCommand);
}
