
using Domain.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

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

            // Unit of Work
            services.AddScoped<IUnitOfWork, UnitOfWork>();

            // Register concrete repositories in this assembly by convention using Scrutor.
            services.Scan(s => s
                .FromAssemblies(typeof(ApplicationDbContext).Assembly)
                .AddClasses(c => c.InNamespaces("Persistence.Repositories"), publicOnly: false)
                .AsImplementedInterfaces()
                .WithScopedLifetime()
            );

            return services;
        }
    }
}
