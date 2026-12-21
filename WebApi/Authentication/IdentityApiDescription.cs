using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
using WebApi.Controllers;

namespace WebApi.Authentication;

internal static class IdentityApiDescription
{
    internal static void DescribeIdentityServer(this SwaggerGenOptions options)
    {
        options.AddSecurityDefinition("OAuth", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.OAuth2,
            Flows = new OpenApiOAuthFlows
            {
                AuthorizationCode = new OpenApiOAuthFlow
                {
                    AuthorizationUrl = new Uri("/connect/authorize", UriKind.Relative),
                    TokenUrl = new Uri("/connect/token", UriKind.Relative),
                    Scopes = IdentityServer.Administrative.ToDictionary(s => s, s => s)
                }
            }
        });
        options.OperationFilter<AdministrativeOperation>();
    }

    private sealed class AdministrativeOperation : IOperationFilter
    {
        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            if (context.MethodInfo.DeclaringType != typeof(AdministrationController)) return;
            var scopes = context.MethodInfo.GetCustomAttributes(typeof(AuthorizeAttribute), false)
                .Cast<AuthorizeAttribute>().Select(a => a.Policy!).ToList();
            operation.Security = [new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference("OAuth", context.Document)] = scopes
            }];
            if (context.MethodInfo.Name is "Rename" or "Delete")
            {
                operation.Parameters ??= [];
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "If-Match", In = ParameterLocation.Header, Required = true,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                });
            }
        }
    }
}
