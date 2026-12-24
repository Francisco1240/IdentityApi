using System.Diagnostics;
using System.Text.Json.Serialization;
using Application.Abstractions.Messaging;

namespace Application.Users.ResendEmailConfirmation;

public sealed class ResendEmailConfirmationCommand(string? email) : ICommand
{
    [JsonIgnore, DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal string? Email { get; } = email;

    public override string ToString() => nameof(ResendEmailConfirmationCommand);
}
