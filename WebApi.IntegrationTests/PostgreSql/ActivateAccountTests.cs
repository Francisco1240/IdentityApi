using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Application.Users.ActivateAccount;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ActivateAccountTests(PostgreSqlFixture fixture)
{
    private const string Password = "synthetic password for activation";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private sealed class ActivationClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Activation_RequiresTimeStrictlyBeforeStoredRegistrationExpiry()
    {
        using var observer = fixture.Services.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clock = new ActivationClock();
        await using var factory = new PostgreSqlApiFactory(db.Database.GetConnectionString()!);
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));

        // Only vary the application's eligibility clock. Keep the native token fresh.
        foreach (var offset in new[] { -1, 0, 1 })
        {
            await WithAccountAsync(async (id, code) =>
            {
                var before = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
                clock.Now = before.RegistrationExpiresAtUtc!.Value.AddMicroseconds(offset);
                using var scope = host.Services.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<ISender>()
                    .Send(new ActivateAccountCommand(id, code, Password), Cancellation);
                var after = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
                if (offset < 0)
                {
                    Assert.True(result.IsSuccess);
                    Assert.True(after.EmailConfirmed);
                    Assert.NotNull(after.PasswordHash);
                    Assert.Null(after.RegistrationExpiresAtUtc);
                }
                else
                {
                    AssertInvalid(result);
                    Assert.False(after.EmailConfirmed);
                    Assert.Null(after.PasswordHash);
                    Assert.Equal(before.RegistrationExpiresAtUtc, after.RegistrationExpiresAtUtc);
                    Assert.Equal(before.SecurityStamp, after.SecurityStamp);
                    Assert.Equal(before.ConcurrencyStamp, after.ConcurrencyStamp);
                }
            }, host.Services);
        }
    }

    [Fact]
    public async Task Repeat_DoesNotWriteAgainAndObservesStampChangesFromOtherScopes()
    {
        await WithAccountAsync(async (id, code) =>
        {
            using var scope = fixture.Services.CreateScope();
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var command = new ActivateAccountCommand(id, code, Password);
            Assert.True((await sender.Send(command, Cancellation)).IsSuccess);
            var saved = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
            Assert.True(saved.EmailConfirmed);

            AssertInvalid(await sender.Send(command, Cancellation));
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
            var wrongToken = await users.GenerateUserTokenAsync(other, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1");
            var wrongCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(wrongToken));

            AssertInvalid(await sender.Send(new ActivateAccountCommand(other.Id, code, Password), Cancellation));
            AssertInvalid(await sender.Send(new ActivateAccountCommand(id, wrongCode, Password), Cancellation));
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var saved = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
            Assert.False(saved.EmailConfirmed);
        });
    }

    [Fact]
    public async Task ConcurrentActivations_OnlyWinningPasswordPersists()
    {
        await WithAccountAsync(async (id, code) =>
        {
            var barrier = new ConfirmationBarrier();
            async Task<bool> ActivateAsync(string password)
            {
                using var scope = fixture.Services.CreateScope();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                users.UserValidators.Add(barrier);
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();
                var result = await sender.Send(new ActivateAccountCommand(id, code, password), Cancellation);

                if (result.IsFailure) AssertInvalid(result);
                Assert.False(db.ChangeTracker.HasChanges());
                Assert.Equal(0, await db.SaveChangesAsync(Cancellation));
                return result.IsSuccess;
            }

            var outcomes = await Task.WhenAll(ActivateAsync(Password), ActivateAsync(Password + "2"));
            Assert.NotEqual(outcomes[0], outcomes[1]);
            using var read = fixture.Services.CreateScope();
            var db = read.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var saved = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
            Assert.True(saved.EmailConfirmed);
            var verifier = read.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.Equal(outcomes[0], await verifier.CheckPasswordAsync(saved, Password));
            Assert.Equal(outcomes[1], await verifier.CheckPasswordAsync(saved, Password + "2"));
        });
    }

    [Fact]
    public async Task FailedActivation_RollsBackAndReportsOnlySafeCorrelatedDiagnostics()
    {
        await WithAccountAsync(async (id, code) =>
        {
            using var scope = fixture.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var before = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
            // This fixture owns the disposable database. Inject a real server error after the UPDATE.
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION fail_activation() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'private-storage-marker %', NEW."Email";
                END; $$;
                CREATE TRIGGER fail_activation AFTER UPDATE ON "AspNetUsers"
                FOR EACH ROW WHEN (NEW."EmailConfirmed") EXECUTE FUNCTION fail_activation();
                """, Cancellation);
            try
            {
                using var client = fixture.CreateClient();
                var traceId = ActivityTraceId.CreateRandom();
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/users/activate")
                {
                    Content = JsonContent.Create(new { userId = id, code, password = Password })
                };
                request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");
                using var response = await client.SendAsync(request, Cancellation);
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
                var after = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Cancellation);
                Assert.False(after.EmailConfirmed);
                Assert.Null(after.PasswordHash);
                Assert.Equal(before.SecurityStamp, after.SecurityStamp);
                Assert.Equal(before.ConcurrencyStamp, after.ConcurrencyStamp);
                Assert.Equal(before.RegistrationExpiresAtUtc, after.RegistrationExpiresAtUtc);

                var events = fixture.Logs.Events.Where(e => e.TraceId == traceId).ToArray();
                var diagnostic = Assert.Single(events, e => e.Properties.ContainsKey("SqlState"));
                Assert.Equal(LogEventLevel.Error, diagnostic.Level);
                Assert.Null(diagnostic.Exception);
                Assert.Equal("P0001", Assert.IsType<ScalarValue>(diagnostic.Properties["SqlState"]).Value);
                Assert.Equal("PostgresException", Assert.IsType<ScalarValue>(diagnostic.Properties["ExceptionType"]).Value);
                var formatter = new CompactJsonFormatter();
                using var output = new StringWriter();
                foreach (var entry in events)
                    formatter.Format(entry, output);

                var spans = fixture.Traces.Activities.Where(a => a.TraceId == traceId).ToArray();
                Assert.Contains(spans, a => a.Kind == ActivityKind.Server && a.Status == ActivityStatusCode.Error);
                var failure = Assert.Single(spans, a => a.Source.Name == "Npgsql" &&
                    Equals(a.GetTagItem("db.response.status_code"), "P0001"));
                Assert.Equal(ActivityStatusCode.Error, failure.Status);
                Assert.Contains(failure.Events, e => e.Name == "exception");
                foreach (var span in spans)
                {
                    Assert.Null(span.GetTagItem("db.query.text"));
                    output.WriteLine($"{span.DisplayName} {span.StatusDescription} {string.Join(" ", span.TagObjects)}");
                    foreach (var evt in span.Events)
                        output.WriteLine($"{evt.Name} {string.Join(" ", evt.Tags)}");
                }
                output.WriteLine(await response.Content.ReadAsStringAsync(Cancellation));
                var captured = output.ToString();
                foreach (var value in new[] { "private-storage-marker", before.Email!, Password, id.ToString(), code })
                    Assert.False(captured.Contains(value, StringComparison.OrdinalIgnoreCase), "Sensitive data in diagnostics.");
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("""
                    DROP TRIGGER fail_activation ON "AspNetUsers";
                    DROP FUNCTION fail_activation();
                    """, CancellationToken.None);
            }
        });
    }

    private async Task WithAccountAsync(Func<Guid, string, Task> test, IServiceProvider? services = null)
    {
        using var scope = (services ?? fixture.Services).CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var email = $"confirm-{Guid.NewGuid():N}@example.test";
        var user = new ApplicationUser { RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1), Email = email, UserName = email };
        Assert.True((await users.CreateAsync(user)).Succeeded);
        try
        {
            var token = await users.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1");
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
        Assert.Equal(AccountActivationErrors.InvalidCode, Assert.Single(errors));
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
