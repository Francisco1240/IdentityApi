using Domain.Shared;

namespace Application.Abstractions.Identity;

public interface IEmailConfirmationService
{
    Task<Result> ConfirmAsync(Guid userId, string code, CancellationToken cancellationToken);
}
