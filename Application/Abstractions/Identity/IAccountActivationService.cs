using Domain.Shared;

namespace Application.Abstractions.Identity;

public interface IAccountActivationService
{
    Task<Result> ActivateAsync(Guid userId, string code, string? password, CancellationToken cancellationToken);
}
