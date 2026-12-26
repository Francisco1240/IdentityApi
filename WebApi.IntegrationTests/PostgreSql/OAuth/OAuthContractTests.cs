using WebApi.IntegrationTests.Observability;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Swagger;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class OAuthContractTests(PostgreSqlFixture fixture) : OAuthTest(fixture)
{
    [Fact]
    public Task ProtectedOpenApi_MatchesContractsWithoutPublishingSwagger() => WithServerAsync(async (host, client) =>
    {
        using var measurements = new ActivationMeasurements(host.Services);
        measurements.ObserveDeployment();
        foreach (var slot in new[] { "Signing", "Encryption" })
            Assert.InRange(measurements.Security("certificate.remaining", "slot=" + slot), 1, 2 * 86400);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/swagger/v1/swagger.json", Token)).StatusCode);
        var document = host.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        using var json = JsonDocument.Parse(await document.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_0));
        var paths = json.RootElement.GetProperty("paths");
        var count = 0;
        foreach (var route in paths.EnumerateObject().Where(p => p.Name.StartsWith("/api/admin") || p.Name.StartsWith("/api/account")))
        foreach (var method in route.Value.EnumerateObject())
        {
            count++;
            var responses = method.Value.GetProperty("responses");
            var scopes = Assert.Single(method.Value.GetProperty("security").EnumerateArray()).GetProperty("OAuth");
            Assert.NotEmpty(scopes.EnumerateArray());
            foreach (var status in new[] { "400", "401", "403", "413", "429", "500" })
                Assert.True(responses.TryGetProperty(status, out _));
            Assert.True(responses.GetProperty("429").GetProperty("headers").TryGetProperty("Retry-After", out _));
            var created = method.Name == "post" && route.Name == "/api/admin/roles";
            if (method.Name == "get" || created)
            {
                var success = responses.GetProperty(created ? "201" : "200");
                Assert.True(success.GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
                if (created) Assert.True(success.GetProperty("headers").TryGetProperty("Location", out _));
            }
            else
            {
                Assert.False(responses.GetProperty("204").TryGetProperty("content", out _));
                Assert.False(responses.TryGetProperty("200", out _));
            }
            if (created || route.Name == "/api/admin/roles/{roleId}" && method.Name == "put")
            {
                var body = method.Value.GetProperty("requestBody");
                Assert.True(body.GetProperty("required").GetBoolean());
                Assert.Equal("name", Assert.Single(body.GetProperty("content").GetProperty("application/json")
                    .GetProperty("schema").GetProperty("required").EnumerateArray()).GetString());
                Assert.True(responses.TryGetProperty("415", out _));
            }
            if (route.Name == "/api/admin/roles/{roleId}")
            {
                if (method.Name == "get")
                    Assert.True(responses.GetProperty("200").GetProperty("headers").TryGetProperty("ETag", out _));
                else
                {
                    Assert.Contains(method.Value.GetProperty("parameters").EnumerateArray(),
                        p => p.GetProperty("name").GetString() == "If-Match" && p.GetProperty("required").GetBoolean());
                    Assert.True(responses.TryGetProperty("412", out _) && responses.TryGetProperty("428", out _));
                }
            }
            if (method.Name == "get" && route.Name is "/api/admin/users/{userId}" or "/api/admin/roles/{roleId}/users")
                Assert.Equal(new[] { "identity.roles.read", "identity.users.read" },
                    scopes.EnumerateArray().Select(v => v.GetString()).Order());
        }
        Assert.Equal(18, count);
        var schemas = json.RootElement.GetProperty("components").GetProperty("schemas");
        Assert.Equal(new[] { "id", "name" }, schemas.GetProperty("RoleDto").GetProperty("properties")
            .EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(new[] { "email", "emailConfirmed", "hasPassword", "id", "mfaEnabled" },
            schemas.GetProperty("AccountDetails").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order());
    });
}
