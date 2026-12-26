using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Persistence.Identity;
using Persistence.Email;
using Persistence.Email.Processing;
using Persistence.Email.Scheduling;
using Persistence.Identity.Administration;
using Persistence.Identity.Credentials;
using Persistence.Identity.Mfa;
using Persistence.Identity.Registration;
using Persistence.Identity.Sessions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;

namespace Persistence
{
    public static class DependencyInjection
    {
        public static IServiceCollection AddPersistence(this IServiceCollection services, IConfiguration configuration)
        {
            // Read the provider and connection string from configuration.
            var provider = configuration["DbProvider"]?.ToLowerInvariant();
            var connection = configuration.GetConnectionString("Database");

            if (string.IsNullOrWhiteSpace(provider))
                throw new InvalidOperationException("Config 'DbProvider' no está definida.");
            if (string.IsNullOrWhiteSpace(connection))
                throw new InvalidOperationException("ConnectionString 'Database' no está definida.");

            services.AddDbContext<ApplicationDbContext>(options =>
            {
                switch (provider)
                {
                    case "postgresql":
                        options.UseNpgsql(connection,
                            x => x.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName));
                        break;
                    default:
                        throw new NotSupportedException($"DbProvider '{provider}' no soportado.");
                }
            });

            services.TryAddSingleton(TimeProvider.System);
            services.AddOpenIddict().AddCore(options =>
            {
                options.UseEntityFrameworkCore().UseDbContext<ApplicationDbContext>().ReplaceDefaultEntities<Guid>();
                options.DisableEntityCaching();
            });
            services.AddOptions<ConfirmationEmailPolicyOptions>()
                .Bind(configuration.GetSection("ConfirmationEmailPolicy"))
                .Validate(o => o.IsValid(), "Invalid confirmation email policy limits, intervals or retention.")
                .Validate(o => o.HasValidKey(), "Configure ConfirmationEmailPolicy:RecipientHashKey as Base64 with at least 32 bytes.")
                .ValidateOnStart();
            services.AddScoped<RecipientKeyGenerator>();
            services.AddScoped<SecurityMail>();
            services.AddScoped<AccountCredentials>();
            services.AddScoped<IMfaService, MfaService>();
            services.AddScoped<IAccountSessions, AccountSessions>();
            services.AddScoped<ConfirmationEmailAttemptLimiter>();
            services.AddScoped<IConfirmationEmailAdmission, ConfirmationEmailAdmission>();
            services.AddScoped<ConfirmationEmailCleanup>();
            services.AddScoped<IRecipientAvailability>(provider => provider.GetRequiredService<ConfirmationEmailAttemptLimiter>());
            services.AddOptions<RegistrationOptions>().Bind(configuration.GetSection("Registration"))
                .Validate(o => o.LifetimeDays is >= 1 and <= 365 && o.CleanupIntervalHours is >= 1 and <= 168 &&
                    o.CleanupBatchSize is >= 1 and <= 1000, "Invalid pending registration settings.")
                .ValidateOnStart();
            services.AddScoped<PendingRegistrationCleanup>();
            services.AddDataProtection();
            services.AddIdentityCore<ApplicationUser>(options =>
                {
                    options.Tokens.PasswordResetTokenProvider = AccountTokenProvider.NameId;
                    options.Tokens.ChangeEmailTokenProvider = AccountTokenProvider.NameId;
                    options.Password.RequiredLength = Application.Users.PasswordPolicy.MinimumScalars;
                    options.Password.RequiredUniqueChars = 0;
                    options.Password.RequireDigit = false;
                    options.Password.RequireLowercase = false;
                    options.Password.RequireUppercase = false;
                    options.Password.RequireNonAlphanumeric = false;
                    options.User.RequireUniqueEmail = true;
                    options.SignIn.RequireConfirmedEmail = true;
                    // Email validation remains enabled; do not restrict email-based usernames
                    // to Identity's default ASCII whitelist.
                    options.User.AllowedUserNameCharacters = string.Empty;
                })
                .AddRoles<ApplicationRole>()
                .AddEntityFrameworkStores<ApplicationDbContext>()
                .AddDefaultTokenProviders()
                .AddTokenProvider<SingleUseAuthenticatorProvider>(TokenOptions.DefaultAuthenticatorProvider)
                .AddTokenProvider<AccountTokenProvider>(AccountTokenProvider.NameId);

            // Replace only password validation, retaining Identity's native password hasher.
            services.AddSingleton(_ => new CompromisedPasswords(configuration));
            services.Replace(ServiceDescriptor.Scoped<IPasswordValidator<ApplicationUser>, PasswordPolicyValidator>());
            services.Replace(ServiceDescriptor.Scoped<IUserStore<ApplicationUser>, ProtectedAuthenticatorStore>());
            services.AddScoped<IUserRegistrationService, UserRegistrationService>();
            services.AddScoped<IUserAdministration, UserAdministration>();
            services.AddScoped<AdministrationGuard>();
            services.AddScoped<SessionRevocationService>();
            services.AddScoped<IRoleAdministration, RoleAdministration>();
            services.AddScoped<IAccountActivationService, AccountActivationService>();
            services.AddScoped<IConfirmationEmailDelivery, ConfirmationEmailDelivery>();
            services.AddScoped<ConfirmationEmailJobProcessor>();
            services.AddScoped<IConfirmationEmailScheduler, ConfirmationEmailScheduler>();

            return services;
        }
    }
}
