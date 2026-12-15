using Domain.Shared;

namespace Application.Abstractions.Email;

public interface IConfirmationEmailDelivery
{
    Task<Result> SendByIdAsync(Guid userId, CancellationToken cancellationToken);
    Task<Result> ResendAsync(string email, CancellationToken cancellationToken);
}
