using Application.Users.RegisterUser;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using WebApi.Abstractions;
using WebApi.Contracts.Users;

namespace WebApi.Controllers;

[Route("api/users")]
public sealed class UsersController(ISender sender) : ApiController(sender)
{
    [HttpPost("register")]
    // Apply no-store before MVC can short-circuit with a binding or media type error.
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None, Order = int.MinValue)]
    [EndpointSummary("Register a user")]
    [EndpointDescription("Valid requests for new and existing accounts return 204. This does not guarantee email delivery.")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status500InternalServerError, "application/problem+json")]
    public async Task<IActionResult> Register([FromBody] RegisterUserRequest request, CancellationToken cancellationToken)
    {
        var command = new RegisterUserCommand(request.Email, request.Password);
        var result = await Sender.Send(command, cancellationToken);

        if (result.IsSuccess || result.Error == RegistrationErrors.AccountAlreadyExists)
        {
            return NoContent();
        }

        return HandleFailure(result);
    }
}
