using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Application.Abstractions.Email;
using Application.Users.ActivateAccount;
using Application.Users.RegisterUser;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;
using Persistence.Email;
using Serilog.Formatting.Compact;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class RegisterUserTests(PostgreSqlFixture fixture)
{
    private const string Password = "  synthetic registration phrase  ";

    [Fact]
    public async Task HttpRegistration_RejectsLegacyPasswordAndHidesDuplicates()
    {
        using var client = fixture.CreateClient();
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var email = $"http-{Guid.NewGuid():N}@example.test";
        var cancellation = TestContext.Current.CancellationToken;

        async Task CheckPasswordErrorAsync()
        {
            using var response = await client.PostAsJsonAsync("/api/users/register", new { email, password = "short" }, cancellation);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
            Assert.Equal("Request.Invalid", body.RootElement.GetProperty("type").GetString());
        }

        async Task RegisterAsync(string address)
        {
            using var response = await client.PostAsJsonAsync("/api/users/register",
                new { email = address }, cancellation);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(cancellation));
        }

        try
        {
            await CheckPasswordErrorAsync();
            Assert.False(await db.Users.AnyAsync(u => u.Email == email, cancellation));
            await RegisterAsync(email);
            await CheckPasswordErrorAsync();
            await RegisterAsync(email.ToUpperInvariant());

            var saved = await db.Users.AsNoTracking().SingleAsync(u => u.Email == email, cancellation);
            Assert.False(saved.EmailConfirmed);
            AssertLogsExclude(email, email.ToUpperInvariant(), Password.Trim());
        }
        finally
        {
            await db.Users.Where(u => u.Email == email).ExecuteDeleteAsync(cancellation);
        }
    }

    [Fact]
    public async Task MediatorRegistration_PersistsOneJobWithoutSendingAndKeepsActivationUsable()
    {
        var email = $"josé-{Guid.NewGuid():N}@example.test";
        using var scope = fixture.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new RegisterUserCommand($" {email} "), TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess);
        Assert.Empty(GetSender(scope).Messages);
        Assert.Equal(1, await PendingJobsAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), result.Value.UserId));
        var processor = scope.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
        Assert.True(await processor.ProcessNextAsync(TimeSpan.FromSeconds(90), TestContext.Current.CancellationToken));
        var message = Assert.Single(GetSender(scope).Messages);
        Assert.Equal(result.Value.UserId, message.UserId);
        Assert.Equal(email, message.Recipient);

        using var readScope = fixture.Services.CreateScope();
        var users = readScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var saved = await users.FindByIdAsync(result.Value.UserId.ToString());
        Assert.NotNull(saved);
        Assert.Equal(email, saved.Email);
        Assert.Equal(email, saved.UserName);
        Assert.False(saved.EmailConfirmed);
        Assert.Null(saved.PasswordHash);
        Assert.True(saved.RegistrationExpiresAtUtc > DateTimeOffset.UtcNow);
        Assert.Empty(await users.GetRolesAsync(saved));
        var duplicate = await readScope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new RegisterUserCommand(email.ToUpperInvariant()), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationErrors.AccountAlreadyExists, duplicate.Error);
        Assert.Empty(GetSender(readScope).Messages);
        var db = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(0, await PendingJobsAsync(db, saved.Id));

        var confirmation = await readScope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new ActivateAccountCommand(message.UserId, message.Code, Password), TestContext.Current.CancellationToken);
        Assert.True(confirmation.IsSuccess);
        using var verifyScope = fixture.Services.CreateScope();
        var manager = verifyScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var confirmed = await manager.FindByIdAsync(message.UserId.ToString());
        Assert.NotNull(confirmed);
        Assert.True(confirmed.EmailConfirmed);
        Assert.Null(confirmed.RegistrationExpiresAtUtc);
        Assert.True(await manager.CheckPasswordAsync(confirmed, Password));
        Assert.False(await manager.CheckPasswordAsync(confirmed, Password.Trim()));
        AssertLogsExclude(Password.Trim(), confirmed.PasswordHash!, email, message.Code);
        Assert.True((await manager.DeleteAsync(confirmed)).Succeeded);
        Assert.Equal(0, await PendingJobsAsync(db, saved.Id));
    }

    private static Task<int> PendingJobsAsync(ApplicationDbContext db, Guid id) =>
        db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value"
            FROM "ConfirmationEmailJobs" j JOIN "AspNetUsers" u ON u."Id" = j."UserId"
            WHERE j."UserId" = {id} AND j."Status" = 0
              AND j."RegistrationExpiresAtUtc" = u."RegistrationExpiresAtUtc"
            """).SingleAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task IdentityValidation_IsReturnedWithoutPersistence()
    {
        const string email = "invalid-email";
        const string code = "Registration.InvalidEmail";
        using var scope = fixture.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new RegisterUserCommand(email), TestContext.Current.CancellationToken);
        Assert.True(result.IsFailure);
        Assert.Equal(code, Assert.Single(Assert.IsAssignableFrom<IValidationResult>(result).Errors).Code);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.False(await db.Users.AnyAsync(user => user.Email == email, TestContext.Current.CancellationToken));
        Assert.Empty(GetSender(scope).Messages);
        AssertLogsExclude(email);
    }

    [Fact]
    public async Task ConcurrentCommands_ReturnOneSuccessAndOneConflict()
    {
        var email = $"register-{Guid.NewGuid():N}@example.test";
        var gate = new RegistrationGate();

        async Task<Result<RegisterUserResponse>> RegisterAsync()
        {
            using var scope = fixture.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var role = new ApplicationRole { Name = $"tracked-{Guid.NewGuid():N}" };
            context.Roles.Add(role);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);

            users.UserValidators.Add(gate);
            var result = await scope.ServiceProvider.GetRequiredService<ISender>()
                .Send(new RegisterUserCommand(email), TestContext.Current.CancellationToken);

            if (result.IsFailure)
            {
                Assert.Empty(GetSender(scope).Messages);
                // Clearing the entire tracker would lose this unrelated role.
                Assert.Empty(context.ChangeTracker.Entries<ApplicationUser>());
                Assert.Equal(EntityState.Unchanged, context.Entry(role).State);
                role.Name += "-updated";
                Assert.Equal(1, await context.SaveChangesAsync(TestContext.Current.CancellationToken));
                var stored = await context.Roles.AsNoTracking()
                    .SingleAsync(item => item.Id == role.Id, TestContext.Current.CancellationToken);
                Assert.Equal(role.Name, stored.Name);
            }
            else
            {
                Assert.Empty(GetSender(scope).Messages);
                Assert.Equal(1, await PendingJobsAsync(context, result.Value.UserId));
            }

            context.Roles.Remove(role);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
            return result;
        }

        var results = await Task.WhenAll(RegisterAsync(), RegisterAsync());
        var success = Assert.Single(results, result => result.IsSuccess);
        Assert.Equal(RegistrationErrors.AccountAlreadyExists, Assert.Single(results, result => result.IsFailure).Error);
        using var readScope = fixture.Services.CreateScope();
        var db = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var saved = await db.Users.SingleAsync(user => user.Email == email, TestContext.Current.CancellationToken);
        Assert.Equal(success.Value.UserId, saved.Id);
        Assert.Null(saved.PasswordHash);
        Assert.NotNull(saved.RegistrationExpiresAtUtc);
        AssertLogsExclude(email);
        var manager = readScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True((await manager.DeleteAsync(saved)).Succeeded);
    }

    [Fact]
    public async Task ExpiredRegistration_RenewsOnlyOnRegistrationAndInvalidatesOriginalLink()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var email = $"renew-{Guid.NewGuid():N}@example.test";
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var command = new RegisterUserCommand(email);
        try
        {
            var first = await sender.Send(command, cancellation);
            var processor = scope.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
            Assert.True(await processor.ProcessNextAsync(TimeSpan.FromSeconds(90), cancellation));
            var original = Assert.Single(GetSender(scope).Messages);
            var id = first.Value.UserId;
            await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(update =>
                update.SetProperty(u => u.RegistrationExpiresAtUtc, DateTimeOffset.UtcNow.AddDays(-1)), cancellation);
            db.ChangeTracker.Clear();
            var scheduler = scope.ServiceProvider.GetRequiredService<IConfirmationEmailScheduler>();
            Assert.True((await scheduler.ScheduleResendAsync(email, cancellation)).IsSuccess);
            Assert.Single(GetSender(scope).Messages);
            var renewed = await sender.Send(command, cancellation);
            Assert.Equal(id, renewed.Value.UserId);
            Assert.Equal(1, await PendingJobsAsync(db, id));
            var states = await db.Database.SqlQuery<short>($"""
                SELECT "Status" AS "Value" FROM "ConfirmationEmailJobs" WHERE "UserId" = {id}
                """).ToListAsync(cancellation);
            Assert.Equal(new short[] { 0, 2 }, states.Order());
            Assert.Single(GetSender(scope).Messages);
            Assert.False(await processor.ProcessNextAsync(TimeSpan.FromSeconds(90), cancellation));
            // Advance the persisted history and the scheduled date past the recipient cooldown.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailAttempts" SET "StartedAtUtc" = "StartedAtUtc" - interval '2 minutes',
                    "CompletedAtUtc" = "CompletedAtUtc" - interval '2 minutes'
                WHERE "JobId" IN (SELECT "Id" FROM "ConfirmationEmailJobs" WHERE "UserId" = {id});
                UPDATE "ConfirmationEmailJobs" SET "NextAttemptAtUtc" = "CreatedAtUtc" WHERE "UserId" = {id};
                """, cancellation);
            Assert.True(await processor.ProcessNextAsync(TimeSpan.FromSeconds(90), cancellation));
            var messages = GetSender(scope).Messages;
            Assert.Equal(2, messages.Count);
            var stale = await sender.Send(new ActivateAccountCommand(id, original.Code, Password), cancellation);
            Assert.Equal(AccountActivationErrors.InvalidCode, Assert.Single(Assert.IsType<ValidationResult>(stale).Errors));
            var weak = await sender.Send(new ActivateAccountCommand(id, messages[1].Code, "weak"), cancellation);
            Assert.True(weak.IsFailure);
            var pending = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, cancellation);
            Assert.False(pending.EmailConfirmed);
            Assert.Null(pending.PasswordHash);
            Assert.True(pending.RegistrationExpiresAtUtc > DateTimeOffset.UtcNow);
            Assert.True((await sender.Send(new ActivateAccountCommand(id, messages[1].Code, Password), cancellation)).IsSuccess);
        }
        finally
        {
            await db.Users.Where(u => u.Email == email).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    private static RecordingEmailSender GetSender(IServiceScope scope) =>
        Assert.IsType<RecordingEmailSender>(scope.ServiceProvider.GetRequiredService<IConfirmationEmailSender>());

    private void AssertLogsExclude(params string[] sensitiveValues)
    {
        var events = fixture.Logs.Events;
        Assert.NotEmpty(events);
        using var output = new StringWriter();
        var formatter = new CompactJsonFormatter();
        foreach (var logEvent in events)
        {
            formatter.Format(logEvent, output);
        }

        // Avoid printing the sensitive value or the log payload if this assertion fails.
        var logs = output.ToString();
        foreach (var value in sensitiveValues)
        {
            Assert.False(logs.Contains(value, StringComparison.Ordinal));
        }
    }

    private sealed class RegistrationGate : IUserValidator<ApplicationUser>
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;
        public async Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user)
        {
            if (Interlocked.Increment(ref _arrivals) == 2) _ready.TrySetResult();
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            return IdentityResult.Success;
        }
    }
}
