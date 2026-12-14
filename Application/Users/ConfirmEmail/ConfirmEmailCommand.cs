using System.Diagnostics;
using System.Text.Json.Serialization;
using Application.Abstractions.Messaging;

namespace Application.Users.ConfirmEmail;

public sealed class ConfirmEmailCommand(Guid userId, string? code) : ICommand
{
    public Guid UserId { get; } = userId;

    // Keep the code out of public properties inspected by structured loggers.
    [JsonIgnore, DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal string? Code { get; } = code;

    public override string ToString() => nameof(ConfirmEmailCommand);
}
