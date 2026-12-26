using WebApi.IntegrationTests.Observability;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Application.Users.RegisterUser;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Persistence;
using Persistence.Email;
using Persistence.Identity;

namespace WebApi.IntegrationTests;

public sealed class UserRegistrationServiceTests
{
    private static ServiceProvider CreateProvider(IdentityResult result, Exception? exception = null,
        DateTimeOffset? blockedUntil = null, bool full = false)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DbProvider"] = "postgresql",
            ["ConnectionStrings:Database"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused"
        }).Build();
        var services = new ServiceCollection().AddLogging().AddPersistence(configuration);
        services.AddScoped<IConfirmationEmailSender, RecordingEmailSender>();
        services.AddScoped<IRecipientAvailability>(_ => new RecipientAvailability(blockedUntil));
        services.AddScoped<IConfirmationEmailAdmission>(_ => new Admission(full));
        services.AddScoped<UserManager<ApplicationUser>>(provider => new ControlledUserManager(provider, result, exception));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Theory]
    [InlineData("InvalidEmail", "Registration.InvalidEmail", ErrorType.Validation)]
    [InlineData("InvalidUserName", "Registration.InvalidEmail", ErrorType.Validation)]
    [InlineData("DuplicateEmail", "Registration.AccountAlreadyExists", ErrorType.Conflict)]
    [InlineData("DuplicateUserName", "Registration.AccountAlreadyExists", ErrorType.Conflict)]
    [InlineData("UnrecognizedProviderCode", "Registration.Failed", ErrorType.Failure)]
    public async Task IdentityErrors_AreTranslatedWithoutInternalDescriptions(string code, string expectedCode, ErrorType type)
    {
        using var provider = CreateProvider(IdentityResult.Failed(new IdentityError { Code = code, Description = "internal-sensitive-details" }));
        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IUserRegistrationService>()
            .RegisterAsync("user@example.test", CancellationToken.None);
        Assert.True(result.IsFailure);
        var error = result is IValidationResult validation ? Assert.Single(validation.Errors) : result.Error;
        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(type, error.Type);
        Assert.DoesNotContain("internal-sensitive-details", error.Message);
    }

    [Fact]
    public async Task MultipleErrors_PreserveValidationAndUseExplicitPrecedence()
    {
        foreach (var unknown in new[] { false, true })
        {
            var errors = new List<IdentityError>
            {
                new() { Code = "InvalidEmail" },
                new() { Code = "InvalidEmail" }, new() { Code = "DuplicateEmail" }
            };
            if (unknown) errors.Add(new() { Code = "Unexpected" });
            using var provider = CreateProvider(IdentityResult.Failed(errors.ToArray()));
            using var scope = provider.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<IUserRegistrationService>()
                .RegisterAsync("user@example.test", CancellationToken.None);
            if (unknown) Assert.Equal(RegistrationErrors.Failed, result.Error);
            else Assert.Equal(new[] { RegistrationErrors.InvalidEmail },
                Assert.IsType<ValidationResult<RegisterUserResponse>>(result).Errors);
        }
    }

    [Fact]
    public async Task EmptyFailure_IsGenericFailure()
    {
        using var provider = CreateProvider(IdentityResult.Failed());
        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IUserRegistrationService>()
            .RegisterAsync("user@example.test", CancellationToken.None);
        Assert.Equal(RegistrationErrors.Failed, result.Error);
    }

    [Theory]
    [InlineData("EmailIndex")]
    [InlineData("UserNameIndex")]
    public async Task KnownUniqueViolations_ReturnConflictAndDetachFailedInsert(string constraint)
    {
        var exception = new DbUpdateException("internal", new PostgresException("internal", "ERROR", "ERROR", "23505", constraintName: constraint));
        using var provider = CreateProvider(IdentityResult.Success, exception);
        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IUserRegistrationService>()
            .RegisterAsync("user@example.test", CancellationToken.None);
        Assert.Equal(RegistrationErrors.AccountAlreadyExists, result.Error);
        Assert.Empty(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChangeTracker.Entries());
    }

    [Theory]
    [InlineData("23505", "AnotherIndex")]
    [InlineData("23505", "UX_ConfirmationEmailJobs_ActiveUser")]
    public async Task UnrelatedDatabaseFailures_AreNotReportedAsDuplicates(string state, string constraint)
    {
        var exception = new DbUpdateException("internal", new PostgresException("internal", "ERROR", "ERROR", state, constraintName: constraint));
        using var provider = CreateProvider(IdentityResult.Success, exception);
        using var scope = provider.CreateScope();
        var caught = await Assert.ThrowsAsync<DbUpdateException>(() => scope.ServiceProvider.GetRequiredService<IUserRegistrationService>()
            .RegisterAsync("user@example.test", CancellationToken.None));
        Assert.Same(exception, caught);
        Assert.Empty(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChangeTracker.Entries());
    }

    [Fact]
    public async Task UnavailableStorage_ReturnsSafeFailureAndDetachesBothInserts()
    {
        var error = new DbUpdateException("private", new PostgresException("private", "ERROR", "ERROR", "08006"));
        using var provider = CreateProvider(IdentityResult.Success, error);
        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IUserRegistrationService>()
            .RegisterAsync("user@example.test", CancellationToken.None);
        Assert.Equal(ConfirmationEmailErrors.SchedulingUnavailable, result.Error);
        Assert.Empty(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChangeTracker.Entries());
    }

    [Fact]
    public async Task Success_ReturnsOnlyIdAndUsesEmailAsUsername()
    {
        using var provider = CreateProvider(IdentityResult.Success);
        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IUserRegistrationService>()
            .RegisterAsync("user@example.test", CancellationToken.None);
        var manager = (ControlledUserManager)scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True(result.IsSuccess);
        Assert.Equal(manager.Created!.Id, result.Value.UserId);
        Assert.Equal("user@example.test", manager.Created.UserName);
        Assert.Null(manager.Created.PasswordHash);
        Assert.True(manager.Created.RegistrationExpiresAtUtc > DateTimeOffset.UtcNow);
        Assert.True(manager.MatchingJobStaged);
        Assert.Equal(manager.Created.Email, manager.Created.UserName);
        Assert.Equal("UserId", Assert.Single(typeof(RegisterUserResponse).GetProperties()).Name);
    }

    [Fact]
    public async Task CancelledCall_DoesNotInvokeUserManager()
    {
        using var provider = CreateProvider(IdentityResult.Success);
        using var scope = provider.CreateScope();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.ServiceProvider.GetRequiredService<IUserRegistrationService>()
            .RegisterAsync("user@example.test", new CancellationToken(true)));
        Assert.Null(((ControlledUserManager)scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()).Created);
    }

    [Fact]
    public async Task RecipientCooldown_DefersTheInitialJobWithoutChangingRegistration()
    {
        var next = DateTimeOffset.UtcNow.AddMinutes(5);
        using var provider = CreateProvider(IdentityResult.Success, blockedUntil: next);
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;
        var result = await services.GetRequiredService<IUserRegistrationService>()
            .RegisterAsync("user@example.test", TestContext.Current.CancellationToken);
        var manager = Assert.IsType<ControlledUserManager>(services.GetRequiredService<UserManager<ApplicationUser>>());
        Assert.True(result.IsSuccess);
        Assert.True(manager.MatchingJobStaged);
        Assert.Equal(next, manager.NextAttemptAtUtc);
        Assert.Empty(Assert.IsType<RecordingEmailSender>(services.GetRequiredService<IConfirmationEmailSender>()).Messages);
    }

    [Fact]
    public async Task FullQueue_RejectsBeforeIdentityOrStaging()
    {
        using var metrics = new ActivationMeasurements();
        using var provider = CreateProvider(IdentityResult.Success, full: true);
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;
        var result = await services.GetRequiredService<IUserRegistrationService>()
            .RegisterAsync("user@example.test", TestContext.Current.CancellationToken);
        Assert.Equal(ConfirmationEmailErrors.SchedulingUnavailable, result.Error);
        Assert.Null(Assert.IsType<ControlledUserManager>(services.GetRequiredService<UserManager<ApplicationUser>>()).Created);
        Assert.Empty(services.GetRequiredService<ApplicationDbContext>().ChangeTracker.Entries());
        Assert.Equal(1, metrics.Sum("scheduling", "operation=register", "outcome=full"));
        Assert.Equal(0, metrics.Sum("attempts"));
    }

    private sealed class Admission(bool full) : IConfirmationEmailAdmission, IDbContextTransaction
    {
        public Task<IDbContextTransaction?> TryBeginAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IDbContextTransaction?>(full ? null : this);

        public Guid TransactionId { get; } = Guid.NewGuid();
        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
        public void Commit() => throw new NotSupportedException();
        public void Rollback() => throw new NotSupportedException();
        public Task RollbackAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecipientAvailability(DateTimeOffset? blockedUntil) : IRecipientAvailability
    {
        public Task<EmailRestriction?> RestrictionAsync(string email, CancellationToken cancellationToken) =>
            Task.FromResult(blockedUntil is { } until ? new EmailRestriction(until, false) : null);
    }

    private sealed class ControlledUserManager(IServiceProvider provider, IdentityResult result, Exception? exception)
        : UserManager<ApplicationUser>(provider.GetRequiredService<IUserStore<ApplicationUser>>(),
            provider.GetRequiredService<IOptions<IdentityOptions>>(), provider.GetRequiredService<IPasswordHasher<ApplicationUser>>(),
            provider.GetServices<IUserValidator<ApplicationUser>>(), provider.GetServices<IPasswordValidator<ApplicationUser>>(),
            provider.GetRequiredService<ILookupNormalizer>(), provider.GetRequiredService<IdentityErrorDescriber>(), provider,
            provider.GetRequiredService<ILogger<UserManager<ApplicationUser>>>())
    {
        private readonly ApplicationDbContext _context = provider.GetRequiredService<ApplicationDbContext>();
        public ApplicationUser? Created { get; private set; }
        public bool MatchingJobStaged { get; private set; }
        public DateTimeOffset? NextAttemptAtUtc { get; private set; }
        public override Task<ApplicationUser?> FindByEmailAsync(string email) => Task.FromResult<ApplicationUser?>(null);

        public override Task<IdentityResult> CreateAsync(ApplicationUser user)
        {
            Created = user;
            var job = Assert.Single(_context.ChangeTracker.Entries(), entry =>
                entry.Metadata.GetTableName() == "ConfirmationEmailJobs");
            NextAttemptAtUtc = (DateTimeOffset?)job.Property("NextAttemptAtUtc").CurrentValue;
            MatchingJobStaged = job.State == EntityState.Added &&
                Equals(job.Property("UserId").CurrentValue, user.Id) &&
                Equals(job.Property("ExpiresAtUtc").CurrentValue, user.RegistrationExpiresAtUtc);
            if (exception is not null)
            {
                _context.Users.Add(user);
                throw exception;
            }
            return Task.FromResult(result);
        }
    }
}
