using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
using WebApi.Authentication;
using WebApi.Controllers;

namespace WebApi.OpenApi;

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
                    Scopes = IdentityServer.Administrative.Concat(IdentityServer.Personal).ToDictionary(s => s, s => s)
                }
            }
        });
        options.MapType<AdministrationController.RoleInput>(() => new OpenApiSchema
        {
            Type = JsonSchemaType.Object, Required = new HashSet<string> { "name" },
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["name"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String, MinLength = 1,
                    Description = "Nonblank, no control characters. At most 256 UTF-16 units after trimming and normalization. Protected names are reserved."
                }
            }
        });
        options.OperationFilter<IdentityOperation>();
    }

    private sealed class IdentityOperation : IOperationFilter
    {
        private const string TargetPolicy = " Self-targeting is forbidden. Protected targets or memberships require a different operational root.";

        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            if (context.MethodInfo.DeclaringType != typeof(AdministrationController) &&
                context.MethodInfo.DeclaringType != typeof(AccountController)) return;
            var scopes = context.MethodInfo.GetCustomAttributes(typeof(AuthorizeAttribute), false)
                .Cast<AuthorizeAttribute>().Select(a => a.Policy!).ToList();
            operation.Security = [new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference("OAuth", context.Document)] = scopes
            }];
            var admin = context.MethodInfo.DeclaringType == typeof(AdministrationController);
            var action = context.MethodInfo.Name;
            var write = context.ApiDescription.HttpMethod != "GET";
            operation.Description = admin
                ? "Requires current administrative membership and MFA." + (write ? " Authentication must be less than 15 minutes old." : "")
                : "Requires a personal identity-api access token.";
            if (admin && write)
                operation.Description += action switch
                {
                    nameof(AdministrationController.Create) or nameof(AdministrationController.Rename) =>
                        " Use a unique, non-reserved role name. Protected roles cannot be renamed.",
                    nameof(AdministrationController.Delete) =>
                        " Protected roles and roles with members or claims cannot be deleted.",
                    nameof(AdministrationController.Assign) =>
                        " Requires an activated, unsuspended target. Protected grants require target MFA and no current lockout." + TargetPolicy,
                    nameof(AdministrationController.Revoke) => TargetPolicy,
                    _ => " Requires an activated account." + TargetPolicy
                };
            if (!admin && write)
                operation.Description += action == nameof(AccountController.RevokeAll)
                    ? " Revokes all sessions and offline grants, including the caller."
                    : " Revokes only a session belonging to the caller and its linked grants.";
            foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
            {
                if (parameter.In != ParameterLocation.Query || parameter.Schema is not OpenApiSchema schema) continue;
                schema.Minimum = "1";
                if (parameter.Name == "pageSize") schema.Maximum = "100";
                else if (!admin)
                {
                    schema.Maximum = "100000";
                    parameter.Description = "50 sessions per page, including live offline grants.";
                }
                else parameter.Description = "The zero-based offset must fit a signed 32-bit integer.";
            }

            var responses = operation.Responses!;
            var problem = context.SchemaGenerator.GenerateSchema(typeof(ProblemDetails), context.SchemaRepository);
            void Error(int status, string? description = null, bool body = true)
            {
                var response = new OpenApiResponse { Description = description ?? ReasonPhrases.GetReasonPhrase(status) };
                if (body)
                    response.Content = new Dictionary<string, OpenApiMediaType>
                    {
                        ["application/problem+json"] = new() { Schema = problem }
                    };
                responses[status.ToString(System.Globalization.CultureInfo.InvariantCulture)] = response;
            }
            void Header(string status, string name, string description, bool required = true)
            {
                var response = (OpenApiResponse)responses[status];
                response.Headers ??= new Dictionary<string, IOpenApiHeader>();
                response.Headers[name] = new OpenApiHeader
                {
                    Required = required, Description = description, Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                };
            }

            Error(400, "Invalid request. Plain HTTP may be rejected without a body.");
            Error(401, "Missing or invalid bearer token.", body: false);
            Header("401", "WWW-Authenticate", "Bearer authentication challenge.", false);
            Error(403, "Insufficient privileges or ineligible account. Authorization middleware may omit the body.");
            Error(413, "Request body exceeds 16 KiB.");
            Error(429);
            Header("429", "Retry-After", "Seconds until retry when available.", false);
            Error(500);
            if (!admin) return;

            Error(503);
            if (action is not (nameof(AdministrationController.Users) or nameof(AdministrationController.Roles)
                or nameof(AdministrationController.Create))) Error(404);
            if (write) Error(409);
            if (action is nameof(AdministrationController.Create) or nameof(AdministrationController.Rename))
            {
                Error(415);
                if (operation.RequestBody is OpenApiRequestBody input) input.Required = true;
            }
            if (action == nameof(AdministrationController.Create)) Header("201", "Location", "Created role URL.");
            if (action == nameof(AdministrationController.RoleById)) Header("200", "ETag", "Strong role version for If-Match.");
            if (action is nameof(AdministrationController.Rename) or nameof(AdministrationController.Delete))
            {
                Error(412, "The supplied role version is stale.");
                Error(428, "If-Match is required.");
                operation.Parameters ??= [];
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "If-Match", Description = "Strong ETag returned by GET role.", In = ParameterLocation.Header, Required = true,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                });
            }
        }
    }
}
