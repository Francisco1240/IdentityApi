using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Application.Users.ActivateAccount;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;
using Persistence.Identity;
using Swashbuckle.AspNetCore.Swagger;
using WebApi.Contracts.Users;
using static WebApi.IntegrationTests.Registration.UserEndpointAssertions;

namespace WebApi.IntegrationTests;

public sealed class ActivationEndpointTests
{
    private const string Route = "/api/users/activate";

    [Fact]
    public async Task ActivateAccount_ValidLinkReturnsEmpty204OnceWithoutExposingTheLink()
    {
        var traces = new CaptureActivities();
        await using var factory = new ApiFactory();
        await using var host = ConfirmationHost(factory, traces);
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var account = scope.ServiceProvider.GetRequiredService<ApplicationUser>();
        var token = await users.GenerateUserTokenAsync(account, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1");
        var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        var payload = new { userId = account.Id, code, password = Password };

        using var response = await PostWithTrace(client, Route, payload, traces, account.Id, code, token);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Cancellation));
        Assert.True(account.EmailConfirmed);
        using var replay = await PostWithTrace(client, Route, payload, traces, account.Id, code, token);
        await AssertErrors(replay, AccountActivationErrors.InvalidCode);

        AssertSafe(FormatLogs(factory), account.Id, code, token);
    }

    [Fact]
    public async Task ActivateAccount_InvalidWrongUserUnknownAndExpiredLinks_ReturnTheSameProblem()
    {
        await using var factory = new ApiFactory();
        var traces = new CaptureActivities();
        await using var host = ConfirmationHost(factory, traces);
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var account = scope.ServiceProvider.GetRequiredService<ApplicationUser>();
        var token = await users.GenerateUserTokenAsync(account, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1");
        var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        var other = new ApplicationUser { SecurityStamp = Guid.NewGuid().ToString() };
        var wrongToken = await users.GenerateUserTokenAsync(other, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1");
        var wrongCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(wrongToken));

        async Task<JsonObject> InvalidLink(Guid userId, string value)
        {
            using var response = await PostWithTrace(client, Route, new { userId, code = value },
                traces, userId, value, token, wrongToken);
            await AssertErrors(response, AccountActivationErrors.InvalidCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var body = await response.Content.ReadAsStringAsync(Cancellation);
            var problem = JsonNode.Parse(body)!.AsObject();
            Assert.True(problem.Remove("traceId"));
            return problem;
        }

        var expected = await InvalidLink(account.Id, "malformed!");
        Assert.True(JsonNode.DeepEquals(expected, await InvalidLink(other.Id, code)));
        Assert.True(JsonNode.DeepEquals(expected, await InvalidLink(account.Id, wrongCode)));
        scope.ServiceProvider.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>()
            .Value.TokenLifespan = TimeSpan.FromMinutes(-1);
        Assert.True(JsonNode.DeepEquals(expected, await InvalidLink(account.Id, code)));
        Assert.False(account.EmailConfirmed);
        AssertSafe(FormatLogs(factory), account.Id, code, token, wrongCode, wrongToken);
    }

    [Fact]
    public async Task ActivateAccount_OpenApiDescribesWriteOnlyBodyAndEmptySuccess()
    {
        await using var factory = new ApiFactory();
        var document = factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var operation = document.Paths[Route].Operations![HttpMethod.Post];
        var schema = operation.RequestBody!.Content!["application/json"].Schema!;
        Assert.Equal(new[] { "code", "password", "userId" }, schema.Required!.Order());
        Assert.True(schema.Properties!["userId"].WriteOnly);
        Assert.Equal("uuid", schema.Properties["userId"].Format);
        Assert.True(schema.Properties["code"].WriteOnly);
        Assert.Equal(4096, schema.Properties["code"].MaxLength);
        var password = schema.Properties["password"];
        Assert.True(password.WriteOnly);
        Assert.Equal("password", password.Format);
        Assert.Equal(15, password.MinLength);
        Assert.Equal(128, password.MaxLength);
        Assert.Equal(new[] { "204", "400", "413", "415", "429", "500" }, operation.Responses!.Keys.Order());
        Assert.True(operation.Responses["204"].Content is null or { Count: 0 });

        var request = new ActivateAccountRequest { UserId = Guid.NewGuid(), Code = "private-code", Password = Password };
        Assert.Equal("{}", JsonSerializer.Serialize(request));
        Assert.Equal(nameof(ActivateAccountRequest), request.ToString());
    }

    private static WebApplicationFactory<Program> ConfirmationHost(
        ApiFactory factory, CaptureActivities traces) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            AccountActivationServiceTests.UseControlledManager(services);
            // Share the account across requests, keeping the manager and context scoped.
            services.AddSingleton(new ApplicationUser { Email = TestEmail, RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1), SecurityStamp = Guid.NewGuid().ToString() });
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(traces));
        }));
}
