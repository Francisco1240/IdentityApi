using System.Text;
using Application.Users.ConfirmEmail;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmEmailTests(PostgreSqlFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Repeat_DoesNotWriteAgainAndObservesStampChangesFromOtherScopes()
    {
        await WithAccountAsync(async (id, code) =>
        {
            using var scope = fixture.Services.CreateScope();
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var command = new ConfirmEmailCommand(id, code);
            Assert.True((await sender.Send(command, Cancellation)).IsSuccess);
            var saved = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
            Assert.True(saved.EmailConfirmed);

            Assert.True((await sender.Send(command, Cancellation)).IsSuccess);
            var repeated = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
            Assert.Equal(saved.ConcurrencyStamp, repeated.ConcurrencyStamp);

            using var other = fixture.Services.CreateScope();
            var users = other.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var current = await users.FindByIdAsync(id.ToString());
            Assert.NotNull(current);
            Assert.True((await users.UpdateSecurityStampAsync(current)).Succeeded);

            AssertInvalid(await sender.Send(command, Cancellation));
            Assert.False(db.ChangeTracker.HasChanges());
        });
    }

    [Fact]
    public async Task WrongUserAndUnknownAccount_ReturnSameErrorWithoutConfirming()
    {
        await WithAccountAsync(async (id, code) =>
        {
            using var scope = fixture.Services.CreateScope();
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var other = new ApplicationUser { SecurityStamp = Guid.NewGuid().ToString() };
            var wrongToken = await users.GenerateEmailConfirmationTokenAsync(other);
            var wrongCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(wrongToken));

            AssertInvalid(await sender.Send(new ConfirmEmailCommand(other.Id, code), Cancellation));
            AssertInvalid(await sender.Send(new ConfirmEmailCommand(id, wrongCode), Cancellation));
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var saved = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
            Assert.False(saved.EmailConfirmed);
        });
    }

    [Fact]
    public async Task ConcurrentConfirmations_BothSucceedWithoutLeavingPendingWrites()
    {
        await WithAccountAsync(async (id, code) =>
        {
            var barrier = new ConfirmationBarrier();
            async Task ConfirmAsync()
            {
                using var scope = fixture.Services.CreateScope();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                users.UserValidators.Add(barrier);
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();
                var result = await sender.Send(new ConfirmEmailCommand(id, code), Cancellation);

                Assert.True(result.IsSuccess);
                Assert.False(db.ChangeTracker.HasChanges());
                Assert.Equal(0, await db.SaveChangesAsync(Cancellation));
            }

            await Task.WhenAll(ConfirmAsync(), ConfirmAsync());
            using var read = fixture.Services.CreateScope();
            var db = read.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var saved = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
            Assert.True(saved.EmailConfirmed);
        });
    }

    private async Task WithAccountAsync(Func<Guid, string, Task> test)
    {
        using var scope = fixture.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var email = $"confirm-{Guid.NewGuid():N}@example.test";
        var user = new ApplicationUser { Email = email, UserName = email };
        Assert.True((await users.CreateAsync(user)).Succeeded);
        try
        {
            var token = await users.GenerateEmailConfirmationTokenAsync(user);
            var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
            await test(user.Id, code);
        }
        finally
        {
            // Confirmation changes the concurrency stamp, so delete with a fresh store.
            using var cleanup = fixture.Services.CreateScope();
            var manager = cleanup.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var current = await manager.FindByIdAsync(user.Id.ToString());
            Assert.NotNull(current);
            Assert.True((await manager.DeleteAsync(current)).Succeeded);
        }
    }

    private static void AssertInvalid(Result result)
    {
        var errors = Assert.IsType<ValidationResult>(result).Errors;
        Assert.Equal(EmailConfirmationErrors.InvalidCode, Assert.Single(errors));
    }

    // Both managers must verify the token against the same version before either store writes.
    private sealed class ConfirmationBarrier : IUserValidator<ApplicationUser>
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        public async Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user)
        {
            if (Interlocked.Increment(ref _arrivals) == 2)
            {
                _ready.TrySetResult();
            }

            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
            return IdentityResult.Success;
        }
    }
}
