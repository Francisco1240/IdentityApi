using Domain.Entities;
using Domain.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Persistence;
using Serilog.Core;

namespace WebApi.IntegrationTests;

public sealed class ApiFactory(string minimumLevel = "Information",
    Func<HealthCheckResult>? databaseHealth = null) : WebApplicationFactory<Program>
{
    private int _databaseHealthCalls;
    public int DatabaseHealthCalls => Volatile.Read(ref _databaseHealthCalls);
    public CaptureSink Sink { get; } = new();
    public static readonly Guid FailureId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    public const string SensitiveMessage = "password=synthetic-secret /private/customer/file.sql";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Production skips startup migrations. Repositories below never use a database provider.
        builder.UseEnvironment("Production");
        builder.UseSetting("OpenTelemetry:OtlpEnabled", "false");
        // Host settings are visible before Program registers persistence services.
        builder.UseSetting("DbProvider", "postgresql");
        builder.UseSetting("ConnectionStrings:Database", "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["DbProvider"] = "postgresql",
                ["OpenTelemetry:OtlpEnabled"] = "false",
                ["ConnectionStrings:Database"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused",
                ["Serilog:MinimumLevel:Default"] = minimumLevel
            }));
        builder.ConfigureTestServices(services =>
        {
            // Replace only the database probe; keep production registration and endpoint selection.
            services.PostConfigure<HealthCheckServiceOptions>(options =>
            {
                var registration = options.Registrations.Single(check => check.Name == "postgresql");
                registration.Factory = _ => new DatabaseHealthDouble(() =>
                {
                    Interlocked.Increment(ref _databaseHealthCalls);
                    return databaseHealth?.Invoke() ?? HealthCheckResult.Healthy();
                });
            });
            services.RemoveAll<ApplicationDbContext>();
            services.RemoveAll<IRepository<Country>>();
            services.RemoveAll<IRepository<Person>>();
            services.RemoveAll<IPersonRepository>();
            services.RemoveAll<IUnitOfWork>();
            services.AddSingleton<ILogEventSink>(Sink);
            services.AddSingleton<TestData>();
            services.AddScoped<IRepository<Country>, Countries>();
            services.AddScoped<IPersonRepository, Persons>();
            services.AddScoped<IRepository<Person>>(provider => provider.GetRequiredService<IPersonRepository>());
            services.AddScoped<IUnitOfWork, UnitOfWorkDouble>();
        });
    }

    public HttpClient CreateHttpsClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    private sealed class TestData
    {
        public System.Collections.Concurrent.ConcurrentDictionary<Guid, Country> Countries { get; } = new();
        public System.Collections.Concurrent.ConcurrentDictionary<Guid, Person> Persons { get; } = new();
    }

    private sealed class DatabaseHealthDouble(Func<HealthCheckResult> check) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken = default) => Task.FromResult(check());
    }

    private sealed class Countries(TestData data) : IRepository<Country>
    {
        public Task<Country?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
        {
            if (id == FailureId)
                throw new InvalidOperationException(SensitiveMessage, new Exception("inner-synthetic-secret"));
            return Task.FromResult(data.Countries.GetValueOrDefault(id));
        }
        public void Add(Country entity) => data.Countries[entity.Id] = entity;
        public void Remove(Country entity) => data.Countries.TryRemove(entity.Id, out _);
    }

    private sealed class Persons(TestData data) : IPersonRepository
    {
        public Task<Person?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult(data.Persons.GetValueOrDefault(id));
        public Task<Person?> GetByIdWithCountryAsync(Guid id, CancellationToken cancellationToken)
            => GetByIdAsync(id, cancellationToken);
        public Task<bool> ExistsByCountryIdAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult(data.Persons.Values.Any(person => person.CountryId == id));
        public void Add(Person entity) => data.Persons[entity.Id] = entity;
        public void Remove(Person entity) => data.Persons.TryRemove(entity.Id, out _);
    }

    private sealed class UnitOfWorkDouble : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
