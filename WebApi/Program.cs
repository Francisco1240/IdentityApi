using Application.Users;
using WebApi.BackgroundServices;
using Application;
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
using WebApi.OpenApi;
using WebApi.RateLimiting;
using WebApi.Authentication;

// A local bootstrap logger captures failures before DI is available without sharing static state.
using var bootstrap = LoggingConfiguration.CreateBootstrapLogger();
try
{
    var operation = args.FirstOrDefault() is "--provision-clients" or "--bootstrap-root" ? args[0] : null;
    var builder = WebApplication.CreateBuilder(operation == null ? args : []);
    builder.Services.AddApplicationLogging(builder.Configuration, builder.Environment);
    builder.Services.AddApplicationTelemetry(builder.Configuration, builder.Environment);
    builder.Services.AddApplication();
    builder.Services.AddPersistence(builder.Configuration);
    var oauth = builder.Configuration.GetSection("OAuth");
    var maintenance = builder.Configuration.GetValue<bool>("Maintenance");
    var enabled = !maintenance && oauth.GetValue<bool>("Enabled");
    var deployment = new DeploymentMetrics();
    if (enabled) builder.Services.AddIdentityServer(oauth, builder.Environment.IsDevelopment(), deployment);
    else builder.Services.Configure<MvcOptions>(o => o.Conventions.Add(new HideIdentityServer()));
    builder.Services.AddConfirmationEmail(builder.Configuration, builder.Environment);
    builder.Services.AddTrustedForwarding();
    builder.Services.AddUserRateLimiting();
    if (!maintenance)
    {
        builder.Services.AddHostedService<PendingRegistrationCleanupWorker>();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(45));
        builder.Services.AddHostedService<ConfirmationEmailWorker>();
        builder.Services.AddHostedService<ConfirmationEmailCleanupWorker>();
    }
    builder.ConfigureProtection(maintenance, deployment);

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
        if (enabled) options.DescribeIdentityServer();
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
                    MinLength = PasswordPolicy.MinimumScalars, MaxLength = PasswordPolicy.MaximumScalars,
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
    app.CheckDeployment(deployment);
    if (operation != null)
    {
        if (!enabled) return 1;
        await using var scope = app.Services.CreateAsyncScope();
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        if (operation == "--provision-clients")
            await Provisioning.ClientsAsync(scope.ServiceProvider, oauth, budget.Token);
        else if (args.Length == 2 && Guid.TryParse(args[1], out var id))
            await Provisioning.RootAsync(scope.ServiceProvider, id, budget.Token);
        else return 1;
        return 0;
    }
    app.UseTrustedForwarding();
    if (maintenance)
    {
        app.Run(context =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = context.Request.Path == "/health/live" ? 200 : 503;
            return Task.CompletedTask;
        });
        await app.RunAsync();
        return 0;
    }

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
        app.UseSwaggerUI(o => o.OAuthUsePkce());
    }

    // Only Development can opt out; all other environments retain HTTPS redirection.
    if (!app.Environment.IsDevelopment() ||
        !app.Configuration.GetValue<bool>("Development:DisableHttpsRedirection"))
    {
        app.UseHttpsRedirection();
    }

    app.UseRouting();
    if (enabled) app.UseIdentityProtection();
    app.UseUserRequestLimits();
    if (enabled)
    {
        app.UseAuthentication();
        app.UseWhen(h => h.Request.Path.StartsWithSegments("/account") ||
            h.Request.Path.StartsWithSegments("/connect/endsession"), branch =>
            branch.Use(async (context, next) =>
            {
                var ticket = await Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions
                    .AuthenticateAsync(context, Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme);
                if (ticket.Principal != null) context.User = ticket.Principal;
                await next();
            }));
        app.MapRazorPages();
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
        .Fatal("Application startup or execution failed ({Type})", exception.GetType().Name);
    return 1;
}
// The host disposes its logger; the local bootstrap logger is flushed by its using scope.

public partial class Program;
