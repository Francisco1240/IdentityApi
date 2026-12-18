using System.Text.Json;
using Application.Abstractions.Email;
using Application.Users.RegisterUser;
using Application.Users.ResendEmailConfirmation;
using Domain.Shared;

namespace Application.UnitTests;

public sealed class ResendEmailConfirmationTests
{
    private const string Email = "josé@example.test";

    [Fact]
    public async Task InvalidInput_ReturnsValidationErrorsBeforeScheduling()
    {
        var calls = 0;
        var handler = new ResendEmailConfirmationCommandHandler(new SchedulerStub
        {
            OnResend = (_, _) =>
            {
                calls++;
                return Task.FromResult(Result.Success());
            }
        });

        foreach (var (input, expected) in new (string?, Error)[]
        {
            (null, RegistrationErrors.EmailRequired),
            ("  ", RegistrationErrors.EmailRequired),
            (new string('a', 257), RegistrationErrors.EmailTooLong),
            ("invalid", RegistrationErrors.InvalidEmail),
            ("one@example.test\r\nBcc: other@example.test", RegistrationErrors.InvalidEmail)
        })
        {
            var result = await handler.Handle(new(input), TestContext.Current.CancellationToken);
            Assert.Same(expected, Assert.Single(Assert.IsType<ValidationResult>(result).Errors));
        }

        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ValidInput_TrimsEmailAndPreservesSchedulingResult(bool available)
    {
        var expected = available ? Result.Success() : Result.Failure(ConfirmationEmailErrors.SchedulingUnavailable);
        var calls = new List<(string, CancellationToken)>();
        var handler = new ResendEmailConfirmationCommandHandler(new SchedulerStub
        {
            OnResend = (email, token) =>
            {
                calls.Add((email, token));
                return Task.FromResult(expected);
            }
        });

        var cancellation = TestContext.Current.CancellationToken;
        Assert.Same(expected, await handler.Handle(new($"  {Email}  "), cancellation));
        Assert.Equal((Email, cancellation), Assert.Single(calls));
    }

    [Fact]
    public async Task UnexpectedSchedulingFailure_IsNotReportedAsSuccess()
    {
        var handler = new ResendEmailConfirmationCommandHandler(new SchedulerStub
        {
            OnResend = (_, _) => throw new InvalidOperationException()
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.Handle(new(Email), TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task CallerCancellation_BeforeOrDuringSchedulingIsPropagated()
    {
        using var caller = new CancellationTokenSource();
        var calls = 0;
        var handler = new ResendEmailConfirmationCommandHandler(new SchedulerStub
        {
            OnResend = (_, token) =>
            {
                calls++;
                caller.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(Result.Success());
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            handler.Handle(new(Email), new CancellationToken(true)).AsTask());
        Assert.Equal(0, calls);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            handler.Handle(new(Email), caller.Token).AsTask());
        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Command_HidesEmailFromTextJsonAndPublicProperties()
    {
        var command = new ResendEmailConfirmationCommand(Email);
        Assert.Equal(nameof(ResendEmailConfirmationCommand), command.ToString());
        Assert.Equal("{}", JsonSerializer.Serialize(command));
        Assert.Empty(command.GetType().GetProperties());
    }
}

internal sealed class SchedulerStub : IConfirmationEmailScheduler
{
    public Func<string, CancellationToken, Task<Result>> OnResend { get; init; } =
        (_, _) => throw new NotSupportedException();

    public Task<Result> ScheduleResendAsync(string email, CancellationToken token) => OnResend(email, token);
}
