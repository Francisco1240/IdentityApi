using Application.Users.RegisterUser;
using Domain.Shared;

namespace Application.Abstractions.Identity;

public interface IUserRegistrationService
{
    Task<Result<RegisterUserResponse>> RegisterAsync(string email, string password, CancellationToken cancellationToken);
}
