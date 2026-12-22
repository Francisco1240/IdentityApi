using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog.Core;

namespace WebApi.IntegrationTests;

public sealed class ApiFactory(string minimumLevel = "Information",
    Func<HealthCheckResult>? databaseHealth = null,
    string? keysPath = null) : WebApplicationFactory<Program>
{
    private int _databaseHealthCalls;
    public int DatabaseHealthCalls => Volatile.Read(ref _databaseHealthCalls);
    public CaptureSink Sink { get; } = new();
    public static readonly Guid FailureId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    public const string SensitiveMessage = "password=synthetic-secret /private/customer/file.sql";

    // Testing test hosts must never inherit real SMTP credentials or destinations.
    internal static void ConfigureTestEmail(IWebHostBuilder builder) =>
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:FromName"] = "IdentityApi",
                ["ConfirmationEmailPolicy:RecipientHashKey"] =
                    Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                ["Email:FromAddress"] = "no-reply@example.test",
                ["Email:ConfirmationUrl"] = "https://example.test/activate",
                ["Smtp:Host"] = "127.0.0.1",
                ["Smtp:Port"] = "1",
                ["Smtp:Security"] = "StartTls",
                ["Smtp:Username"] = "",
                ["Smtp:Password"] = "",
                ["Smtp:Timeout"] = "00:00:02"
            }));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Testing skips startup migrations; this host never opens a database connection.
        builder.UseEnvironment("Testing");
        ConfigureTestEmail(builder);
        builder.UseSetting("OpenTelemetry:OtlpEnabled", "false");
        builder.UseSetting("DataProtection:KeysPath", keysPath ?? string.Empty);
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
            // Producer tests inspect pending work. Consumer tests run the processor explicitly.
            if (!string.Equals(builder.GetSetting("Maintenance"), "true", StringComparison.OrdinalIgnoreCase))
                services.Remove(services.Single(d => d.ImplementationType == typeof(WebApi.BackgroundServices.ConfirmationEmailWorker)));
            // Only key persistence tests use a private temporary directory.
            if (keysPath is null)
            {
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
            }

            // Keep production health check registration and endpoint selection.
            services.PostConfigure<HealthCheckServiceOptions>(options =>
            {
                var registration = options.Registrations.Single(check => check.Name == "postgresql");
                registration.Factory = _ => new DatabaseHealthDouble(() =>
                {
                    Interlocked.Increment(ref _databaseHealthCalls);
                    return databaseHealth?.Invoke() ?? HealthCheckResult.Healthy();
                });
            });
            services.AddSingleton<ILogEventSink>(Sink);
            services.AddControllers().AddApplicationPart(typeof(InfrastructureController).Assembly);
        });
    }

    public HttpClient CreateHttpsClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    private sealed class DatabaseHealthDouble(Func<HealthCheckResult> check) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken = default) => Task.FromResult(check());
    }

}
