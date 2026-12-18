using System.Text.Json;
using Application.Abstractions.Identity;
using Application.Users.ActivateAccount;
using Domain.Shared;

namespace Application.UnitTests;

public sealed class ActivateAccountTests
{
    [Theory]
    [InlineData(true, "code")]
    [InlineData(false, null)]
    [InlineData(false, "")]
    [InlineData(false, "   ")]
    public async Task MissingInputs_ReturnTheSameErrorWithoutCallingIdentity(bool emptyId, string? code)
    {
        var service = new ConfirmationStub();
        var command = new ActivateAccountCommand(emptyId ? Guid.Empty : Guid.NewGuid(), code, "password");
        var result = await new ActivateAccountCommandHandler(service).Handle(command, CancellationToken.None);

        var errors = Assert.IsType<ValidationResult>(result).Errors;
        Assert.Equal(AccountActivationErrors.InvalidCode, Assert.Single(errors));
        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public async Task Handler_PassesInputsUnchangedAndPreservesResults()
    {
        using var cancellation = new CancellationTokenSource();
        var id = Guid.NewGuid();
        foreach (var expected in new[] { Result.Success(), AccountActivationErrors.InvalidLink(),
                     Result.Failure(AccountActivationErrors.Failed) })
        {
            var service = new ConfirmationStub { Response = expected };
            var handler = new ActivateAccountCommandHandler(service);
            var result = await handler.Handle(new(id, " a-b_c ", "  password  "), cancellation.Token);

            Assert.Same(expected, result);
            Assert.Equal(1, service.Calls);
            Assert.Equal(id, service.UserId);
            Assert.Equal(" a-b_c ", service.Code);
            Assert.Equal("  password  ", service.Password);
            Assert.Equal(cancellation.Token, service.Cancellation);
        }
    }

    [Fact]
    public async Task Cancellation_PreventsConfirmation()
    {
        var service = new ConfirmationStub();
        var handler = new ActivateAccountCommandHandler(service);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await handler.Handle(new(Guid.NewGuid(), "code", null), new CancellationToken(true)));
        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public void Command_DoesNotExposeCodeInPublicPropertiesJsonOrText()
    {
        var command = new ActivateAccountCommand(Guid.NewGuid(), "synthetic-sensitive-code", "private");
        Assert.Equal(nameof(ActivateAccountCommand), command.ToString());
        Assert.Empty(command.GetType().GetProperties());
        Assert.Equal("{}", JsonSerializer.Serialize(command));
    }
}

internal sealed class ConfirmationStub : IAccountActivationService
{
    public Result Response { get; init; } = Result.Success();
    public Guid UserId { get; private set; }
    public string? Code { get; private set; }
    public string? Password { get; private set; }
    public CancellationToken Cancellation { get; private set; }
    public int Calls { get; private set; }

    public Task<Result> ActivateAsync(Guid userId, string code, string? password, CancellationToken cancellationToken)
    {
        Calls++;
        UserId = userId;
        Code = code;
        Password = password;
        Cancellation = cancellationToken;
        return Task.FromResult(Response);
    }
}
