using Application.Users.RegisterUser;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Persistence;
using WebApi.Abstractions;

namespace WebApi.IntegrationTests;

// Registered only by test factories; never part of the production application.
[Route("test/infrastructure")]
public sealed class InfrastructureController(ISender sender) : ApiController(sender)
{
    [HttpGet("{id:guid}")]
    public IActionResult Get(Guid id)
    {
        if (id == ApiFactory.FailureId)
            throw new InvalidOperationException(ApiFactory.SensitiveMessage, new Exception("inner-synthetic-secret"));
        return HandleFailure(Result.Failure(Error.NotFound));
    }

    [HttpPost]
    public IActionResult Create([FromBody] Input input) => string.IsNullOrWhiteSpace(input.Name)
        ? HandleFailure(ValidationResult.WithErrors([Error.Validation]))
        : Created("/test/infrastructure/created", new { input.Name });

    [HttpDelete("{id:guid}")]
    public IActionResult Delete(Guid id) => HandleFailure(Result.Failure(Error.Conflict));

    [HttpGet("errors/{type}")]
    public IActionResult Failure(ErrorType type)
    {
        var error = type is ErrorType.Failure or ErrorType.None
            ? new Error("Internal.DatabaseFailure", ApiFactory.SensitiveMessage, type)
            : new Error("Public.Code", "Public message.", type);

        return HandleFailure(Result.Failure(error));
    }

    [HttpGet("registration-failure")]
    public IActionResult RegistrationFailure() =>
        HandleFailure(Result.Failure<RegisterUserResponse>(RegistrationErrors.Failed));

    [HttpGet("validation-errors")]
    public IActionResult ValidationErrors() =>
        HandleFailure(ValidationResult<RegisterUserResponse>.WithErrors(
            [RegistrationErrors.EmailRequired, RegistrationErrors.PasswordRequired]));

    [HttpGet("database")]
    public async Task<IActionResult> QueryDatabase([FromServices] ApplicationDbContext db, CancellationToken token)
    {
        // A real read-only command makes the Npgsql child-span assertion independent of connectivity probes.
        var value = await db.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\"").SingleAsync(token);
        return Ok(value);
    }

    public sealed record Input(string? Name);
}
