using Application.Abstractions.Email;

namespace WebApi.Email;

public static class EmailConfiguration
{
    public static IServiceCollection AddConfirmationEmail(this IServiceCollection services,
        IConfiguration configuration, IHostEnvironment environment)
    {
        var development = environment.IsDevelopment();

        services.AddOptions<EmailOptions>()
            .Bind(configuration.GetSection("Email"))
            .Validate(options => options.IsValid(development),
                "Configure a single sender mailbox, a sender name and a trusted confirmation URL.")
            .ValidateOnStart();

        services.AddOptions<SmtpOptions>()
            .Bind(configuration.GetSection("Smtp"))
            .Validate(options => options.IsValid(development),
                "Check SMTP host, port, required TLS mode, credentials and timeout (1-30 seconds).")
            .ValidateOnStart();

        services.AddOptions<ConfirmationEmailWorkerOptions>()
            .Bind(configuration.GetSection("ConfirmationEmailWorker"))
            .Validate(options => options.IsValid(), "Invalid activation worker intervals or lease duration.")
            .ValidateOnStart();

        services.AddScoped<IConfirmationEmailSender, SmtpConfirmationEmailSender>();
        return services;
    }
}
