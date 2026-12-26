using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Application.Users.RegisterUser;
using Domain.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;
using Swashbuckle.AspNetCore.Swagger;
using WebApi.Contracts.Users;
using static WebApi.IntegrationTests.Registration.UserEndpointAssertions;

namespace WebApi.IntegrationTests;

public sealed class RegistrationEndpointTests
{
    private const string Route = "/api/users/register";

    [Fact]
    public async Task RegistrationAndDuplicate_ReturnEmpty204WithoutExposingCredentialsOrUserId()
    {
        var registration = new RegistrationStub();
        var traces = new CaptureActivities();
        await using var original = new ApiFactory();
        await using var host = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IUserRegistrationService>(registration);
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(traces));
        }));
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

        foreach (var outcome in new[] { Error.None, RegistrationErrors.AccountAlreadyExists, RegistrationErrors.Failed, ConfirmationEmailErrors.SchedulingUnavailable })
        {
            registration.Outcome = outcome;
            var payload = new { email = $" {TestEmail} " };
            using var response = await PostWithTrace(client, Route, payload, traces, registration.Id);
            var body = await response.Content.ReadAsStringAsync(Cancellation);
            Assert.True(response.Headers.CacheControl?.NoStore);
            if (outcome == ConfirmationEmailErrors.SchedulingUnavailable)
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            }
            else if (outcome == RegistrationErrors.Failed)
            {
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
                Assert.DoesNotContain(RegistrationErrors.Failed.Code, body);
                Assert.Contains("An unexpected error occurred.", body);
            }
            else
            {
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                Assert.Empty(body);
                Assert.Null(response.Headers.Location);
                Assert.Null(response.Content.Headers.ContentType);
            }
        }

        Assert.Equal(4, registration.Calls);
        Assert.True(registration.ReceivedExpectedEmail);
        AssertSafe(FormatLogs(original), registration.Id);
    }

    [Fact]
    public async Task Registration_RejectsMissingEmailAndLegacyPassword()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        // The real Identity manager has no reachable database in this host.
        using var empty = await client.PostAsJsonAsync(Route, new { }, Cancellation);
        await AssertErrors(empty, RegistrationErrors.EmailRequired);
        using var weak = await client.PostAsJsonAsync(Route, new { email = TestEmail, password = "short" }, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Contains("Request.Invalid", await weak.Content.ReadAsStringAsync(Cancellation));
    }

    [Fact]
    public async Task BindingAndMediaTypeErrors_AreSanitizedAndNotCached()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var invalid = await client.PostAsJsonAsync(Route, new { email = TestEmail, password = new[] { Password } }, Cancellation);
        using var text = await client.PostAsync(Route, new StringContent(Password), Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, text.StatusCode);
        foreach (var response in new[] { invalid, text })
        {
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var body = await response.Content.ReadAsStringAsync(Cancellation);
            Assert.DoesNotContain(TestEmail, body);
            Assert.DoesNotContain("synthetic password", body);
        }
    }

    [Fact]
    public async Task OpenApi_DescribesWriteOnlyInputAndEmptySuccess()
    {
        await using var factory = new ApiFactory();
        var document = factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        Assert.DoesNotContain(document.Paths.Keys, path => path.StartsWith("/api/admin") || path.StartsWith("/api/account"));
        var operation = document.Paths[Route].Operations![HttpMethod.Post];
        Assert.False(string.IsNullOrWhiteSpace(operation.Summary));
        var schema = operation.RequestBody!.Content!["application/json"].Schema!;
        Assert.Equal("email", Assert.Single(schema.Required!));
        Assert.False(schema.AdditionalPropertiesAllowed);
        Assert.True(schema.Properties!["email"].WriteOnly);
        Assert.Equal(new[] { "204", "400", "413", "415", "429", "500", "503" }, operation.Responses!.Keys.Order());
        Assert.True(operation.Responses["204"].Content is null or { Count: 0 });

        var request = new RegisterUserRequest { Email = TestEmail };
        Assert.Equal("{}", JsonSerializer.Serialize(request));
        Assert.Equal(nameof(RegisterUserRequest), request.ToString());
    }

    [Fact]
    public async Task RateLimitedRegistration_SkipsHandlerAndPreservesPrivacy()
    {
        var registration = new RegistrationStub { Outcome = RegistrationErrors.AccountAlreadyExists };
        var traces = new CaptureActivities();
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:Register:PermitLimit", "1");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IUserRegistrationService>(registration);
                services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(traces));
            });
        });
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var payload = new { email = TestEmail };
        using var first = await client.PostAsJsonAsync(Route, payload, Cancellation);
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        using var rejected = await PostWithTrace(client, Route, new { email = TestEmail, password = Password }, traces, registration.Id);
        Assert.Equal(1, registration.Calls);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.True(rejected.Headers.CacheControl?.NoStore);
        Assert.True(rejected.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync(Cancellation));
        Assert.Equal(429, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Request.RateLimitExceeded", problem.RootElement.GetProperty("type").GetString());
        AssertSafe(FormatLogs(factory), registration.Id);
    }

    private sealed class RegistrationStub : IUserRegistrationService
    {
        public Guid Id { get; } = Guid.NewGuid();
        public Error Outcome { get; set; } = Error.None;
        public int Calls { get; private set; }
        public bool ReceivedExpectedEmail { get; private set; } = true;

        public Task<Result<RegisterUserResponse>> RegisterAsync(string email, CancellationToken token)
        {
            Calls++;
            ReceivedExpectedEmail &= email == TestEmail;
            return Task.FromResult(Outcome == Error.None
                ? Result.Success(new RegisterUserResponse(Id))
                : Result.Failure<RegisterUserResponse>(Outcome));
        }
    }
}
