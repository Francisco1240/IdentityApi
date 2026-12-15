using Application;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Persistence;
using Serilog;
using WebApi.Email;
using WebApi.ExceptionHandling;
using WebApi.Observability;

// A local bootstrap logger captures failures before DI is available without sharing static state.
using var bootstrap = LoggingConfiguration.CreateBootstrapLogger();
try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Services.AddApplicationLogging(builder.Configuration, builder.Environment);
    builder.Services.AddApplicationTelemetry(builder.Configuration, builder.Environment);
    builder.Services.AddApplication();
    builder.Services.AddPersistence(builder.Configuration);
    builder.Services.AddConfirmationEmail(builder.Configuration, builder.Environment);

    var protection = builder.Services.AddDataProtection().SetApplicationName("IdentityApi");
    var keysPath = builder.Configuration["DataProtection:KeysPath"];
    if (!string.IsNullOrWhiteSpace(keysPath))
    {
        protection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
    }

    builder.Services.AddHealthChecks()
        .AddDbContextCheck<ApplicationDbContext>(
            name: "postgresql",
            failureStatus: HealthStatus.Unhealthy,
            tags: ["ready"]);
    builder.Services.AddControllers().ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
        {
            // Binding errors can contain submitted values and JSON paths.
            var http = context.HttpContext;
            var factory = http.RequestServices.GetRequiredService<ProblemDetailsFactory>();
            var problem = factory.CreateProblemDetails(http,
                statusCode: StatusCodes.Status400BadRequest,
                title: "Validation Error",
                type: "Request.Invalid",
                detail: "The request is invalid.");

            return new BadRequestObjectResult(problem);
        };
    });
    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
    builder.Services.AddProblemDetails();
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();

    await using var app = builder.Build();

    if (app.Environment.IsDevelopment())
    {
        using var scope = app.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        dbContext.Database.Migrate();
    }

    // Wrap exception handling so completion events include the final HTTP status.
    app.UseApplicationRequestLogging();
    app.UseExceptionHandler();

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }

    // Only Development can opt out; all other environments retain HTTPS redirection.
    if (!app.Environment.IsDevelopment() ||
        !app.Configuration.GetValue<bool>("Development:DisableHttpsRedirection"))
    {
        app.UseHttpsRedirection();
    }

    app.UseAuthorization();
    app.MapControllers();
    app.MapHealthChecks("/health/live", new HealthCheckOptions
    {
        Predicate = _ => false
    });
    app.MapHealthChecks("/health/ready", new HealthCheckOptions
    {
        Predicate = registration => registration.Tags.Contains("ready")
    });
    await app.RunAsync();
    return 0;
}
catch (HostAbortedException)
{
    // EF Core and WebApplicationFactory may intentionally stop host construction.
    throw;
}
catch (Exception exception)
{
    bootstrap.ForContext("SourceContext", "WebApi.Startup")
        .Fatal(exception, "Application startup or execution failed");
    return 1;
}
// The host disposes its logger; the local bootstrap logger is flushed by its using scope.

public partial class Program;
