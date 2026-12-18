using Application.Users.ActivateAccount;
using Application.Users.RegisterUser;
using Application.Users.ResendEmailConfirmation;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using WebApi.RateLimiting;
using WebApi.Abstractions;
using WebApi.Contracts.Users;

namespace WebApi.Controllers;

[Route("api/users")]
// Apply no-store before MVC can short-circuit with a binding or media type error.
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None, Order = int.MinValue)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge, "application/problem+json",
    Description = "Request body exceeds 16 KiB.")]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests, "application/problem+json",
    Description = "Request or concurrency limit exceeded. Retry-After in seconds is provided for IP limits.")]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status500InternalServerError, "application/problem+json")]
public sealed class UsersController(ISender sender) : ApiController(sender)
{
    [HttpPost("register")]
    [EnableRateLimiting(nameof(UserRequestLimits.Register))]
    [EndpointSummary("Register a user")]
    [EndpointDescription("Valid requests for new and existing accounts return 204. This does not guarantee email delivery.")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Register([FromBody] RegisterUserRequest request, CancellationToken cancellationToken)
    {
        var command = new RegisterUserCommand(request.Email);
        var result = await Sender.Send(command, cancellationToken);

        if (result.IsSuccess || result.Error == RegistrationErrors.AccountAlreadyExists)
        {
            return NoContent();
        }

        return HandleFailure(result);
    }

    [HttpPost("activate")]
    [EnableRateLimiting(nameof(UserRequestLimits.ActivateAccount))]
    [EndpointSummary("Activate an account and set its password")]
    [EndpointDescription("Activation returns 204 once. Invalid, expired or consumed links return 400.")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ActivateAccount([FromBody] ActivateAccountRequest request, CancellationToken cancellationToken)
    {
        var command = new ActivateAccountCommand(request.UserId, request.Code, request.Password);
        var result = await Sender.Send(command, cancellationToken);

        return result.IsSuccess ? NoContent() : HandleFailure(result);
    }

    [HttpPost("resend-confirmation")]
    [EnableRateLimiting(nameof(UserRequestLimits.ResendConfirmation))]
    [EndpointSummary("Request another activation email")]
    [EndpointDescription("A valid email address returns 204 regardless of account status or delivery outcome.")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ResendConfirmation(
        [FromBody] ResendEmailConfirmationRequest request, CancellationToken cancellationToken)
    {
        var command = new ResendEmailConfirmationCommand(request.Email);
        var result = await Sender.Send(command, cancellationToken);

        return result.IsSuccess ? NoContent() : HandleFailure(result);
    }
}
