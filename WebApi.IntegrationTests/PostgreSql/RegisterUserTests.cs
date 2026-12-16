using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Application.Abstractions.Email;
using Application.Users.ConfirmEmail;
using Application.Users.RegisterUser;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;
using Serilog.Formatting.Compact;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class RegisterUserTests(PostgreSqlFixture fixture)
{
    private const string Password = "  synthetic registration phrase  ";

    [Fact]
    public async Task HttpRegistration_ValidatesPasswordRegardlessOfAccountExistenceAndHidesDuplicates()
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
            var error = Assert.Single(body.RootElement.GetProperty("errors").EnumerateArray());
            Assert.Equal(RegistrationErrors.PasswordTooShort.Code, error.GetProperty("code").GetString());
            Assert.Equal(RegistrationErrors.PasswordTooShort.Message, error.GetProperty("message").GetString());
        }

        async Task RegisterAsync(string address)
        {
            using var response = await client.PostAsJsonAsync("/api/users/register",
                new { email = address, password = Password }, cancellation);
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
            AssertLogsExclude(email, email.ToUpperInvariant(), Password.Trim(), saved.PasswordHash!);
        }
        finally
        {
            await db.Users.Where(u => u.Email == email).ExecuteDeleteAsync(cancellation);
        }
    }

    [Fact]
    public async Task MediatorRegistration_PersistsAccountRejectsDuplicateAndConfirmsWithDeliveredCode()
    {
        var email = $"josé-{Guid.NewGuid():N}@example.test";
        using var scope = fixture.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new RegisterUserCommand($" {email} ", Password), TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess);
        var message = Assert.Single(GetOutbox(scope).Messages);
        Assert.Equal(result.Value.UserId, message.UserId);
        Assert.Equal(email, message.Recipient);

        using var readScope = fixture.Services.CreateScope();
        var users = readScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var saved = await users.FindByIdAsync(result.Value.UserId.ToString());
        Assert.NotNull(saved);
        Assert.Equal(email, saved.Email);
        Assert.Equal(email, saved.UserName);
        Assert.False(saved.EmailConfirmed);
        Assert.False(string.IsNullOrEmpty(saved.PasswordHash));
        Assert.True(await users.CheckPasswordAsync(saved, Password));
        Assert.False(await users.CheckPasswordAsync(saved, Password.Trim()));
        Assert.Empty(await users.GetRolesAsync(saved));
        var duplicate = await readScope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new RegisterUserCommand(email.ToUpperInvariant(), Password), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationErrors.AccountAlreadyExists, duplicate.Error);
        Assert.Empty(GetOutbox(readScope).Messages);

        var confirmation = await readScope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new ConfirmEmailCommand(message.UserId, message.Code), TestContext.Current.CancellationToken);
        Assert.True(confirmation.IsSuccess);
        using var verifyScope = fixture.Services.CreateScope();
        var manager = verifyScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var confirmed = await manager.FindByIdAsync(message.UserId.ToString());
        Assert.NotNull(confirmed);
        Assert.True(confirmed.EmailConfirmed);
        AssertLogsExclude(Password.Trim(), saved.PasswordHash, email, message.Code);
        Assert.True((await manager.DeleteAsync(confirmed)).Succeeded);
    }

    [Fact]
    public async Task FailedDelivery_LeavesRegistrationPersistedAndUnconfirmed()
    {
        var email = $"failed-delivery-{Guid.NewGuid():N}@example.test";
        using var scope = fixture.Services.CreateScope();
        var outbox = GetOutbox(scope);
        outbox.OnSend = _ => throw new InvalidOperationException($"private SMTP reply for {email}");

        var result = await scope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new RegisterUserCommand(email, Password), TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        var message = Assert.Single(outbox.Messages);
        Assert.Equal(result.Value.UserId, message.UserId);
        using var readScope = fixture.Services.CreateScope();
        var users = readScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var saved = await users.FindByIdAsync(result.Value.UserId.ToString());
        Assert.NotNull(saved);
        Assert.Equal(email, saved.Email);
        Assert.False(saved.EmailConfirmed);
        AssertLogsExclude(email, message.Code, "private SMTP reply", Password.Trim(), saved.PasswordHash!);
        Assert.True((await users.DeleteAsync(saved)).Succeeded);
    }

    [Theory]
    [InlineData("invalid-email", false, "Registration.InvalidEmail")]
    [InlineData("valid@example.test", true, "Registration.PasswordTooShort")]
    public async Task IdentityValidation_IsReturnedWithoutPersistence(string email, bool tooShort, string code)
    {
        var password = tooShort ? "tiny-test-key" : Password;
        using var scope = fixture.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new RegisterUserCommand(email, password), TestContext.Current.CancellationToken);
        Assert.True(result.IsFailure);
        Assert.Equal(code, Assert.Single(Assert.IsAssignableFrom<IValidationResult>(result).Errors).Code);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.False(await db.Users.AnyAsync(user => user.Email == email, TestContext.Current.CancellationToken));
        Assert.Empty(GetOutbox(scope).Messages);
        AssertLogsExclude(password.Trim());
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
                .Send(new RegisterUserCommand(email, Password), TestContext.Current.CancellationToken);

            if (result.IsFailure)
            {
                Assert.Empty(GetOutbox(scope).Messages);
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
                Assert.Equal(result.Value.UserId, Assert.Single(GetOutbox(scope).Messages).UserId);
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
        Assert.False(string.IsNullOrEmpty(saved.PasswordHash));
        AssertLogsExclude(Password.Trim(), saved.PasswordHash);
        var manager = readScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True((await manager.DeleteAsync(saved)).Succeeded);
    }

    private static RecordingEmailSender GetOutbox(IServiceScope scope) =>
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
