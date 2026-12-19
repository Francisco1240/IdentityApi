using Application.Abstractions.Email;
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
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable, "application/problem+json",
        Description = "Scheduling is temporarily unavailable or the activation queue is full.")]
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

        return SchedulingFailure(result);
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
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable, "application/problem+json",
        Description = "Scheduling is temporarily unavailable or the activation queue is full.")]
    [EnableRateLimiting(nameof(UserRequestLimits.ResendConfirmation))]
    [EndpointSummary("Request another activation email")]
    [EndpointDescription("Returns 204 for scheduled, already pending and ineligible requests. Delivery is asynchronous.")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ResendConfirmation(
        [FromBody] ResendEmailConfirmationRequest request, CancellationToken cancellationToken)
    {
        var command = new ResendEmailConfirmationCommand(request.Email);
        var result = await Sender.Send(command, cancellationToken);

        return result.IsSuccess ? NoContent() : SchedulingFailure(result);
    }

    private IActionResult SchedulingFailure(Domain.Shared.Result result) =>
        result.Error == ConfirmationEmailErrors.SchedulingUnavailable
            ? Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Service Unavailable",
                type: result.Error.Code, detail: result.Error.Message)
            : HandleFailure(result);
}
