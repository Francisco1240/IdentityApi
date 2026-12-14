using System.Text.Json;
using Application.Abstractions.Identity;
using Application.Users.ConfirmEmail;
using Domain.Shared;

namespace Application.UnitTests;

public sealed class ConfirmEmailTests
{
    [Theory]
    [InlineData(true, "code")]
    [InlineData(false, null)]
    [InlineData(false, "")]
    [InlineData(false, "   ")]
    public async Task MissingInputs_ReturnTheSameErrorWithoutCallingIdentity(bool emptyId, string? code)
    {
        var service = new ConfirmationStub();
        var command = new ConfirmEmailCommand(emptyId ? Guid.Empty : Guid.NewGuid(), code);
        var result = await new ConfirmEmailCommandHandler(service).Handle(command, CancellationToken.None);

        var errors = Assert.IsType<ValidationResult>(result).Errors;
        Assert.Equal(EmailConfirmationErrors.InvalidCode, Assert.Single(errors));
        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public async Task Handler_PassesInputsUnchangedAndPreservesResults()
    {
        using var cancellation = new CancellationTokenSource();
        var id = Guid.NewGuid();
        foreach (var expected in new[] { Result.Success(), EmailConfirmationErrors.InvalidLink(),
                     Result.Failure(EmailConfirmationErrors.Failed) })
        {
            var service = new ConfirmationStub { Response = expected };
            var handler = new ConfirmEmailCommandHandler(service);
            var result = await handler.Handle(new(id, " a-b_c "), cancellation.Token);

            Assert.Same(expected, result);
            Assert.Equal(1, service.Calls);
            Assert.Equal(id, service.UserId);
            Assert.Equal(" a-b_c ", service.Code);
            Assert.Equal(cancellation.Token, service.Cancellation);
        }
    }

    [Fact]
    public async Task Cancellation_PreventsConfirmation()
    {
        var service = new ConfirmationStub();
        var handler = new ConfirmEmailCommandHandler(service);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await handler.Handle(new(Guid.NewGuid(), "code"), new CancellationToken(true)));
        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public void Command_DoesNotExposeCodeInPublicPropertiesJsonOrText()
    {
        var command = new ConfirmEmailCommand(Guid.NewGuid(), "synthetic-sensitive-code");
        Assert.Equal(nameof(ConfirmEmailCommand), command.ToString());
        Assert.Equal("UserId", Assert.Single(command.GetType().GetProperties()).Name);
        Assert.Equal(JsonSerializer.Serialize(new { command.UserId }), JsonSerializer.Serialize(command));
    }
}

internal sealed class ConfirmationStub : IEmailConfirmationService
{
    public Result Response { get; init; } = Result.Success();
    public Guid UserId { get; private set; }
    public string? Code { get; private set; }
    public CancellationToken Cancellation { get; private set; }
    public int Calls { get; private set; }

    public Task<Result> ConfirmAsync(Guid userId, string code, CancellationToken cancellationToken)
    {
        Calls++;
        UserId = userId;
        Code = code;
        Cancellation = cancellationToken;
        return Task.FromResult(Response);
    }
}
