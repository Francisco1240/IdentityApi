using System.Diagnostics;
using System.Text;
using Application.Abstractions.Email;
using Application.Users.ResendEmailConfirmation;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmationEmailDeliveryTests(PostgreSqlFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RepeatedDelivery_UsesStoredMailboxAndKeepsBothTokensValidWithoutWrites()
    {
        await WithAccountAsync(async (services, user, sender) =>
        {
            var delivery = services.GetRequiredService<IConfirmationEmailDelivery>();
            var users = services.GetRequiredService<UserManager<ApplicationUser>>();
            var db = services.GetRequiredService<ApplicationDbContext>();
            var email = user.Email!;
            var stamp = user.SecurityStamp;
            var version = user.ConcurrencyStamp;
            user.Email = "unsaved@example.test";

            Assert.True((await delivery.SendByIdAsync(user.Id, Cancellation)).IsSuccess);
            var mediator = services.GetRequiredService<ISender>();
            var resend = new ResendEmailConfirmationCommand($"  {email.ToUpperInvariant()}  ");
            using var activity = new Activity("resend").Start();
            Assert.True((await mediator.Send(resend, Cancellation)).IsSuccess);
            Assert.Null(activity.GetTagItem("resend_email_confirmation.delivery_failed"));

            Assert.Equal("unsaved@example.test", user.Email);
            var saved = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id, Cancellation);
            Assert.Equal(stamp, saved.SecurityStamp);
            Assert.Equal(version, saved.ConcurrencyStamp);
            Assert.False(saved.EmailConfirmed);
            Assert.Equal(2, sender.Messages.Count);
            Assert.True(sender.Messages[0].Code != sender.Messages[1].Code);
            foreach (var message in sender.Messages)
            {
                Assert.Equal(email, message.Recipient);
                Assert.Equal(saved.Id, message.UserId);
                var bytes = WebEncoders.Base64UrlDecode(message.Code);
                Assert.True(WebEncoders.Base64UrlEncode(bytes) == message.Code);
                Assert.True(await users.VerifyUserTokenAsync(saved, TokenOptions.DefaultProvider,
                    "IdentityApi.AccountActivation.v1", Encoding.UTF8.GetString(bytes)));
            }
        });
    }

    [Fact]
    public async Task UnknownAndAlreadyConfirmedAccounts_SucceedWithoutSending()
    {
        await WithAccountAsync(async (services, user, sender) =>
        {
            var delivery = services.GetRequiredService<IConfirmationEmailDelivery>();
            var db = services.GetRequiredService<ApplicationDbContext>();
            await db.Users.Where(u => u.Id == user.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(u => u.EmailConfirmed, true), Cancellation);

            Assert.True((await delivery.SendByIdAsync(user.Id, Cancellation)).IsSuccess);
            var mediator = services.GetRequiredService<ISender>();
            using var activity = new Activity("resend").Start();
            Assert.True((await mediator.Send(new ResendEmailConfirmationCommand(user.Email), Cancellation)).IsSuccess);
            Assert.True((await mediator.Send(new ResendEmailConfirmationCommand("missing@example.test"), Cancellation)).IsSuccess);
            Assert.Null(activity.GetTagItem("resend_email_confirmation.delivery_failed"));
            Assert.Empty(sender.Messages);
        });
    }

    [Fact]
    public async Task SenderFailures_AreSanitizedAndCallerCancellationIsPreserved()
    {
        await WithAccountAsync(async (services, user, sender) =>
        {
            var delivery = services.GetRequiredService<IConfirmationEmailDelivery>();
            sender.OnSend = _ => throw new InvalidOperationException(user.Email);
            Assert.Same(ConfirmationEmailErrors.DeliveryFailed, (await delivery.SendByIdAsync(user.Id, Cancellation)).Error);

            sender.OnSend = _ => Task.FromResult(Result.Failure(Error.NullValue));
            Assert.Same(ConfirmationEmailErrors.DeliveryFailed, (await delivery.SendByIdAsync(user.Id, Cancellation)).Error);

            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            sender.OnSend = token =>
            {
                caller.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(Result.Success());
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery.SendByIdAsync(user.Id, caller.Token));
            Assert.Equal(3, sender.Messages.Count);

            using var activity = new Activity("resend").Start();
            sender.OnSend = _ => Task.FromResult(Result.Failure(ConfirmationEmailErrors.DeliveryFailed));
            var mediator = services.GetRequiredService<ISender>();
            var result = await mediator.Send(new ResendEmailConfirmationCommand(user.Email), Cancellation);
            Assert.True(result.IsSuccess);
            Assert.Equal(true, activity.GetTagItem("resend_email_confirmation.delivery_failed"));
            Assert.Equal(4, sender.Messages.Count);
        });
    }

    private async Task WithAccountAsync(Func<IServiceProvider, ApplicationUser, RecordingEmailSender, Task> test)
    {
        using var source = fixture.Services.CreateScope();
        var db = source.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var factory = new PostgreSqlApiFactory(db.Database.GetConnectionString()!);
        var sender = new RecordingEmailSender();
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IConfirmationEmailSender>(sender)));
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var email = $"delivery-{Guid.NewGuid():N}@example.test";
        var user = new ApplicationUser { RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1), UserName = email, Email = email };
        Assert.True((await users.CreateAsync(user)).Succeeded);
        try
        {
            await test(scope.ServiceProvider, user, sender);
        }
        finally
        {
            await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(Cancellation);
        }
    }
}
