using Domain.Shared;

namespace Application.Abstractions.Email;

public interface IConfirmationEmailSender
{
    Task<Result> SendAsync(
        string recipient,
        Guid userId,
        string code,
        CancellationToken cancellationToken);
}
