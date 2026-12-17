using Application.Users.ConfirmEmail;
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
        var command = new RegisterUserCommand(request.Email, request.Password);
        var result = await Sender.Send(command, cancellationToken);

        if (result.IsSuccess || result.Error == RegistrationErrors.AccountAlreadyExists)
        {
            return NoContent();
        }

        return HandleFailure(result);
    }

    [HttpPost("confirm-email")]
    [EnableRateLimiting(nameof(UserRequestLimits.ConfirmEmail))]
    [EndpointSummary("Confirm an email address")]
    [EndpointDescription("A valid link returns 204, including on repeat requests. Invalid or expired links return 400.")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ConfirmEmail([FromBody] ConfirmEmailRequest request, CancellationToken cancellationToken)
    {
        var command = new ConfirmEmailCommand(request.UserId, request.Code);
        var result = await Sender.Send(command, cancellationToken);

        return result.IsSuccess ? NoContent() : HandleFailure(result);
    }

    [HttpPost("resend-confirmation")]
    [EnableRateLimiting(nameof(UserRequestLimits.ResendConfirmation))]
    [EndpointSummary("Request another confirmation email")]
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
