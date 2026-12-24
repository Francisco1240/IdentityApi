using Application.Abstractions.Email;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;

namespace WebApi.IntegrationTests;

internal sealed class RecordingEmailSender : IConfirmationEmailSender
{
    public List<EmailPurpose> Purposes { get; } = [];
    public List<(string Recipient, Guid UserId, string Code)> Messages { get; } = [];
    public Func<CancellationToken, Task<Outcome>> OnSend { get; set; } = _ => Task.FromResult(Outcome.Accepted);

    public Task<Outcome> SendAsync(string recipient, Guid userId, string code, CancellationToken cancellationToken,
        EmailPurpose purpose = EmailPurpose.Activation)
    {
        Purposes.Add(purpose);
        Messages.Add((recipient, userId, code));
        return OnSend(cancellationToken);
    }
}
