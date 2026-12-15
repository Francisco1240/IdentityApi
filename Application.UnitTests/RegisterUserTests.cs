using System.Diagnostics;
using Application.Abstractions.Email;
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
        var delivery = new DeliveryStub();
        var result = await new RegisterUserCommandHandler(service, delivery).Handle(new("  ", null), CancellationToken.None);
        var validation = Assert.IsType<ValidationResult<RegisterUserResponse>>(result);
        Assert.Equal(new[] { RegistrationErrors.EmailRequired, RegistrationErrors.PasswordRequired }, validation.Errors);
        Assert.Equal(0, service.Calls);
        Assert.Empty(delivery.Requests);
    }

    [Fact]
    public async Task LongEmail_IsRejectedBeforeService()
    {
        var service = new RegistrationStub();
        var delivery = new DeliveryStub();
        var result = await new RegisterUserCommandHandler(service, delivery)
            .Handle(new(new string('a', 257), "value"), CancellationToken.None);
        Assert.Equal(RegistrationErrors.EmailTooLong, Assert.Single(Assert.IsAssignableFrom<IValidationResult>(result).Errors));
        Assert.Equal(0, service.Calls);
        Assert.Empty(delivery.Requests);
    }

    [Fact]
    public async Task Handler_TrimsEmailPreservesPasswordAndReturnsResultUnchanged()
    {
        var service = new RegistrationStub();
        const string password = "  synthetic pass phrase  ";
        using var cancellation = new CancellationTokenSource();
        var delivery = new DeliveryStub();
        var result = await new RegisterUserCommandHandler(service, delivery)
            .Handle(new(" user@example.test ", password), cancellation.Token);
        Assert.Same(service.Result, result);
        Assert.Equal("user@example.test", service.Email);
        Assert.Equal(password, service.Password);
        Assert.Equal(cancellation.Token, service.Token);
        Assert.Equal(1, service.Calls);
        Assert.Equal(result.Value.UserId, Assert.Single(delivery.Requests));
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
            var delivery = new DeliveryStub();
            var result = await new RegisterUserCommandHandler(service, delivery)
                .Handle(new("user@example.test", "value"), CancellationToken.None);
            Assert.Same(expected, result);
            Assert.Empty(delivery.Requests);
        }
    }

    [Fact]
    public async Task Cancellation_PreventsRegistration()
    {
        var service = new RegistrationStub();
        var delivery = new DeliveryStub();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await new RegisterUserCommandHandler(service, delivery)
                .Handle(new("user@example.test", "value"), new CancellationToken(true)));
        Assert.Equal(0, service.Calls);
        Assert.Empty(delivery.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterPersistence_CallerCancellationAndDeliveryFailurePreserveSuccess(bool throws)
    {
        using var caller = new CancellationTokenSource();
        var service = new RegistrationStub { OnRegistered = caller.Cancel };
        var delivery = new DeliveryStub
        {
            Response = throws
                ? Task.FromException<Result>(new InvalidOperationException("private delivery details"))
                : Task.FromResult(Result.Failure(ConfirmationEmailErrors.DeliveryFailed))
        };
        using var activity = new Activity("registration").Start();

        var result = await new RegisterUserCommandHandler(service, delivery)
            .Handle(new("user@example.test", "value"), caller.Token);

        Assert.True(caller.IsCancellationRequested);
        Assert.Same(service.Result, result);
        Assert.Equal(result.Value.UserId, Assert.Single(delivery.Requests));
        Assert.False(delivery.Token.IsCancellationRequested);
        Assert.Equal(true, activity.GetTagItem("registration.confirmation_delivery_failed"));
        Assert.DoesNotContain(activity.TagObjects, tag => tag.Value?.ToString()?.Contains("private delivery details") == true);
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
    public Action? OnRegistered { get; init; }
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
        OnRegistered?.Invoke();
        return Task.FromResult(Result);
    }
}

internal sealed class DeliveryStub : IConfirmationEmailDelivery
{
    public List<Guid> Requests { get; } = [];
    public CancellationToken Token { get; private set; }
    public Task<Result> Response { get; init; } = Task.FromResult(Result.Success());

    public Task<Result> SendByIdAsync(Guid userId, CancellationToken cancellationToken)
    {
        Requests.Add(userId);
        Token = cancellationToken;
        return Response;
    }

    public Func<string, CancellationToken, Task<Result>> OnResend { get; init; } =
        (_, _) => throw new NotSupportedException();

    public Task<Result> ResendAsync(string email, CancellationToken cancellationToken) =>
        OnResend(email, cancellationToken);
}
