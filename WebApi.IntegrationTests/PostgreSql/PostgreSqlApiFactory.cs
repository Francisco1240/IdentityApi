using Application.Abstractions.Email;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;
using Serilog.Core;
using Serilog.Formatting.Compact;

namespace WebApi.IntegrationTests.PostgreSql;

internal sealed class PostgreSqlApiFactory(string connectionString, string? keysPath = null) : WebApplicationFactory<Program>
{
    public CaptureActivities Traces { get; } = new();
    public CaptureSink Logs { get; } = new();

    internal void CheckDiagnostics(params string[] markers)
    {
        Assert.NotEmpty(Logs.Events);
        Assert.NotEmpty(Traces.Activities);
        using var output = new StringWriter();
        var formatter = new CompactJsonFormatter();
        foreach (var log in Logs.Events)
            formatter.Format(log, output);
        foreach (var span in Traces.Activities)
        {
            output.WriteLine($"{span.DisplayName} {span.StatusDescription} {string.Join(" ", span.TagObjects)}");
            foreach (var evt in span.Events)
                output.WriteLine($"{evt.Name} {string.Join(" ", evt.Tags)}");
        }
        var data = output.ToString();
        foreach (var marker in markers)
            Assert.False(data.Contains(marker, StringComparison.OrdinalIgnoreCase), "Sensitive diagnostics.");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Production prevents Program from applying migrations or loading Development User Secrets.
        builder.UseEnvironment("Production");
        ApiFactory.ConfigureTestEmail(builder);
        builder.UseSetting("OpenTelemetry:OtlpEnabled", "false");
        builder.UseSetting("DataProtection:KeysPath", keysPath ?? string.Empty);
        builder.ConfigureTestServices(services =>
        {
            // Producer tests inspect pending work. Consumer tests run the processor explicitly.
            services.Remove(services.Single(d => d.ImplementationType == typeof(WebApi.BackgroundServices.ConfirmationEmailWorker)));
            if (keysPath is null)
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.AddScoped<IConfirmationEmailSender, RecordingEmailSender>();
            services.AddSingleton<ILogEventSink>(Logs);
            services.AddControllers().AddApplicationPart(typeof(InfrastructureController).Assembly);
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(Traces));
        });
        builder.UseSetting("DbProvider", "postgresql");
        builder.UseSetting("ConnectionStrings:Database", connectionString);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["DbProvider"] = "postgresql",
                ["DataProtection:KeysPath"] = keysPath ?? string.Empty,
                ["OpenTelemetry:OtlpEnabled"] = "false",
                ["ConnectionStrings:Database"] = connectionString
            }));
    }
}
