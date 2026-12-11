
using Microsoft.Extensions.DependencyInjection;
using Mediator;

namespace Application
{
    public static class DependencyInjection
    {
        public static IServiceCollection AddApplication(this IServiceCollection services)
        {
            services.AddMediator((MediatorOptions options) =>
            {
                options.ServiceLifetime = ServiceLifetime.Scoped;
                options.GenerateTypesAsInternal = true;
                options.Assemblies = [typeof(AssemblyReference)];
            });

            return services;
        }
    }
}
