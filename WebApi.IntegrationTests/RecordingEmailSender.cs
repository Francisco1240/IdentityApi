using Application.Abstractions.Email;
using Domain.Shared;

namespace WebApi.IntegrationTests;

internal sealed class RecordingEmailSender : IConfirmationEmailSender
{
    public List<(string Recipient, Guid UserId, string Code)> Messages { get; } = [];
    public Func<CancellationToken, Task<Result>> OnSend { get; set; } = _ => Task.FromResult(Result.Success());

    public Task<Result> SendAsync(string recipient, Guid userId, string code, CancellationToken cancellationToken)
    {
        Messages.Add((recipient, userId, code));
        return OnSend(cancellationToken);
    }
}
