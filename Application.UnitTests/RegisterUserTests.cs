using Application.Abstractions.Identity;
using Application.Users.RegisterUser;
using Domain.Shared;
using System.Text.Json;

namespace Application.UnitTests;

public sealed class RegisterUserTests
{
    [Fact]
    public async Task MissingInputs_ReturnMultipleErrorsWithoutCallingService()
    {
        var service = new RegistrationStub();
        var result = await new RegisterUserCommandHandler(service).Handle(new("  ", null), CancellationToken.None);
        var validation = Assert.IsType<ValidationResult<RegisterUserResponse>>(result);
        Assert.Equal(new[] { RegistrationErrors.EmailRequired, RegistrationErrors.PasswordRequired }, validation.Errors);
        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public async Task LongEmail_IsRejectedBeforeService()
    {
        var service = new RegistrationStub();
        var result = await new RegisterUserCommandHandler(service).Handle(new(new string('a', 257), "value"), CancellationToken.None);
        Assert.Equal(RegistrationErrors.EmailTooLong, Assert.Single(Assert.IsAssignableFrom<IValidationResult>(result).Errors));
        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public async Task Handler_TrimsEmailPreservesPasswordAndReturnsResultUnchanged()
    {
        var service = new RegistrationStub();
        const string password = "  synthetic pass phrase  ";
        using var cancellation = new CancellationTokenSource();
        var result = await new RegisterUserCommandHandler(service).Handle(new(" user@example.test ", password), cancellation.Token);
        Assert.Same(service.Result, result);
        Assert.Equal("user@example.test", service.Email);
        Assert.Equal(password, service.Password);
        Assert.Equal(cancellation.Token, service.Token);
        Assert.Equal(1, service.Calls);
    }

    [Fact]
    public async Task Handler_PreservesValidationConflictAndUnknownFailures()
    {
        foreach (var expected in new Result<RegisterUserResponse>[]
        {
            ValidationResult<RegisterUserResponse>.WithErrors([RegistrationErrors.InvalidEmail, RegistrationErrors.PasswordTooShort]),
            Result.Failure<RegisterUserResponse>(RegistrationErrors.AccountAlreadyExists),
            Result.Failure<RegisterUserResponse>(RegistrationErrors.Failed)
        })
        {
            var service = new RegistrationStub { Result = expected };
            var result = await new RegisterUserCommandHandler(service).Handle(new("user@example.test", "value"), CancellationToken.None);
            Assert.Same(expected, result);
        }
    }

    [Fact]
    public async Task Cancellation_PreventsRegistration()
    {
        var service = new RegistrationStub();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await new RegisterUserCommandHandler(service).Handle(new("user@example.test", "value"), new CancellationToken(true)));
        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public void CommandFormattingAndSerialization_DoNotExposePassword()
    {
        var command = new RegisterUserCommand("user@example.test", "synthetic-sensitive-value");
        Assert.Equal(nameof(RegisterUserCommand), command.ToString());
        Assert.DoesNotContain(command.Password!, JsonSerializer.Serialize(command));
        Assert.DoesNotContain("Password", JsonSerializer.Serialize(command));
    }
}

internal sealed class RegistrationStub : IUserRegistrationService
{
    public Result<RegisterUserResponse> Result { get; init; } = Domain.Shared.Result.Success(new RegisterUserResponse(Guid.NewGuid()));
    public int Calls { get; private set; }
    public string? Email { get; private set; }
    public string? Password { get; private set; }
    public CancellationToken Token { get; private set; }
    public Task<Result<RegisterUserResponse>> RegisterAsync(string email, string password, CancellationToken cancellationToken)
    {
        Calls++;
        Email = email;
        Password = password;
        Token = cancellationToken;
        return Task.FromResult(Result);
    }
}
