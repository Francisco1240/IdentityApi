using System.Diagnostics;
using System.Text.Json;
using Application.Abstractions.Email;
using Application.Users.RegisterUser;
using Application.Users.ResendEmailConfirmation;
using Domain.Shared;

namespace Application.UnitTests;

public sealed class ResendEmailConfirmationTests
{
    private const string Email = "josé@example.test";
    private const string FailureTag = "resend_email_confirmation.delivery_failed";

    [Fact]
    public async Task InvalidInput_ReturnsValidationErrorsBeforeDelivery()
    {
        var calls = 0;
        var handler = new ResendEmailConfirmationCommandHandler(new DeliveryStub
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
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("timeout")]
    [InlineData("exception")]
    public async Task ValidInput_AlwaysReturnsSuccessAndOnlyFlagsOperationalFailures(string outcome)
    {
        var calls = new List<(string Email, CancellationToken Token)>();
        var handler = new ResendEmailConfirmationCommandHandler(new DeliveryStub
        {
            OnResend = (email, token) =>
            {
                calls.Add((email, token));
                return outcome switch
                {
                    "success" => Task.FromResult(Result.Success()),
                    "failure" => Task.FromResult(Result.Failure(ConfirmationEmailErrors.DeliveryFailed)),
                    "timeout" => Task.FromCanceled<Result>(new CancellationToken(true)),
                    _ => throw new InvalidOperationException($"private SMTP reply for {email}")
                };
            }
        });
        using var activity = new Activity("resend").Start();
        var cancellation = TestContext.Current.CancellationToken;

        var result = await handler.Handle(new($"  {Email}  "), cancellation);

        Assert.Equal((Email, cancellation), Assert.Single(calls));
        Assert.True(Assert.IsType<Result>(result).IsSuccess);
        Assert.Equal(Error.None, result.Error);
        Assert.Equal(ActivityStatusCode.Unset, activity.Status);
        Assert.Empty(activity.Events);
        if (outcome == "success")
        {
            Assert.Empty(activity.TagObjects);
        }
        else
        {
            var tag = Assert.Single(activity.TagObjects);
            Assert.Equal(FailureTag, tag.Key);
            Assert.Equal(true, tag.Value);
        }
    }

    [Fact]
    public async Task CallerCancellation_BeforeOrDuringDeliveryIsPropagatedWithoutFailureTag()
    {
        using var caller = new CancellationTokenSource();
        using var activity = new Activity("resend").Start();
        var calls = 0;
        var handler = new ResendEmailConfirmationCommandHandler(new DeliveryStub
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
        Assert.Null(activity.GetTagItem(FailureTag));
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
