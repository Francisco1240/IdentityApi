using WebApi.BackgroundServices;
using Application;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.OpenApi;
using Persistence;
using Serilog;
using WebApi.Contracts.Users;
using WebApi.Email;
using WebApi.ExceptionHandling;
using WebApi.Forwarding;
using WebApi.Observability;
using WebApi.RateLimiting;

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
    builder.Services.AddTrustedForwarding();
    builder.Services.AddUserRateLimiting();
    builder.Services.AddHostedService<PendingRegistrationCleanupWorker>();
    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(45));
    builder.Services.AddHostedService<ConfirmationEmailWorker>();
    builder.Services.AddHostedService<ConfirmationEmailCleanupWorker>();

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
    builder.Services.AddSwaggerGen(options =>
    {
        // Describe input constraints without adding MVC validators ahead of the command.
        static OpenApiSchema EmailSchema() => new()
        {
            Type = JsonSchemaType.String, Format = "email", WriteOnly = true,
            Description = "Up to 256 UTF-16 code units after trimming."
        };

        options.MapType<RegisterUserRequest>(() => new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            Required = new HashSet<string> { "email" },
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["email"] = EmailSchema()
            }
        });
        options.MapType<ActivateAccountRequest>(() => new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Required = new HashSet<string> { "userId", "code", "password" },
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["userId"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String, Format = "uuid", WriteOnly = true
                },
                ["password"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String, Format = "password", WriteOnly = true,
                    MinLength = 15, MaxLength = 128,
                    Description = "Unicode characters, including spaces. Whitespace is preserved."
                },
                ["code"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String, WriteOnly = true, MaxLength = 4096,
                    Description = "Unpadded Base64Url code from the activation link fragment. Send it only in the JSON body."
                }
            }
        });
        options.MapType<ResendEmailConfirmationRequest>(() => new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Required = new HashSet<string> { "email" },
            Properties = new Dictionary<string, IOpenApiSchema> { ["email"] = EmailSchema() }
        });
    });

    await using var app = builder.Build();
    app.UseTrustedForwarding();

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

    app.UseRouting();
    app.UseUserRequestLimits();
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
