using System.Text;
using Application.Abstractions.Email;
using Application.Users.ResendEmailConfirmation;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;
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
            var (jobId, lockId) = await ReserveAsync(services, user);
            var users = services.GetRequiredService<UserManager<ApplicationUser>>();
            var db = services.GetRequiredService<ApplicationDbContext>();
            var email = user.Email!;
            var stamp = user.SecurityStamp;
            var version = user.ConcurrencyStamp;
            user.Email = "unsaved@example.test";

            Assert.Equal(Outcome.Accepted, await delivery.SendReservedAsync(jobId, lockId, Cancellation));
            Assert.Equal(Outcome.Accepted, await delivery.SendReservedAsync(jobId, lockId, Cancellation));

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
    public async Task ConfirmedAccount_SkipsDeliveryAndNoResendIsScheduled()
    {
        await WithAccountAsync(async (services, user, sender) =>
        {
            var delivery = services.GetRequiredService<IConfirmationEmailDelivery>();
            var (jobId, lockId) = await ReserveAsync(services, user);
            var db = services.GetRequiredService<ApplicationDbContext>();
            await db.Users.Where(u => u.Id == user.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(u => u.EmailConfirmed, true), Cancellation);

            Assert.Equal(Outcome.Ineligible, await delivery.SendReservedAsync(jobId, lockId, Cancellation));
            var mediator = services.GetRequiredService<ISender>();
            Assert.True((await mediator.Send(new ResendEmailConfirmationCommand(user.Email), Cancellation)).IsSuccess);
            Assert.True((await mediator.Send(new ResendEmailConfirmationCommand("missing@example.test"), Cancellation)).IsSuccess);
            Assert.Empty(sender.Messages);
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM \"ConfirmationEmailJobs\"").SingleAsync(Cancellation));
        });
    }

    [Fact]
    public async Task SenderFailures_AreSanitizedAndShutdownDrainsInFlightSend()
    {
        await WithAccountAsync(async (services, user, sender) =>
        {
            var delivery = services.GetRequiredService<IConfirmationEmailDelivery>();
            var (jobId, lockId) = await ReserveAsync(services, user);
            sender.OnSend = _ => throw new InvalidOperationException(user.Email);
            Assert.Equal(Outcome.DeliveryUnknown, await delivery.SendReservedAsync(jobId, lockId, Cancellation));

            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            sender.OnSend = token =>
            {
                caller.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(Outcome.Accepted);
            };
            Assert.Equal(Outcome.Accepted, await delivery.SendReservedAsync(jobId, lockId, caller.Token));
            Assert.Equal(2, sender.Messages.Count);
        });
    }

    private static async Task<(Guid, Guid)> ReserveAsync(IServiceProvider services, ApplicationUser user)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var jobId = Guid.NewGuid();
        var lockId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ConfirmationEmailJobs"
                ("Id","UserId","RegistrationExpiresAtUtc","CreatedAtUtc","NextAttemptAtUtc","Status","LockId","LockedUntilUtc")
            SELECT {jobId},"Id","RegistrationExpiresAtUtc",now(),now(),1,{lockId},now() + interval '90 seconds'
            FROM "AspNetUsers" WHERE "Id" = {user.Id}
            """, Cancellation);
        return (jobId, lockId);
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
