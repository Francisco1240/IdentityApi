namespace Application.Abstractions.Email;

public interface IConfirmationEmailSender
{
    Task<ConfirmationEmailDeliveryOutcome> SendAsync(
        string recipient,
        Guid userId,
        string code,
        CancellationToken cancellationToken, EmailPurpose purpose = EmailPurpose.Activation);
}
