using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Application.Users.ActivateAccount;
using Application.Users.RegisterUser;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;
using Persistence.Identity;
using Serilog.Formatting.Compact;
using Swashbuckle.AspNetCore.Swagger;
using WebApi.Contracts.Users;

namespace WebApi.IntegrationTests;

public sealed class UsersControllerTests
{
    private const string Route = "/api/users/register";
    private const string ConfirmationRoute = "/api/users/activate";
    private const string ResendRoute = "/api/users/resend-confirmation";
    private const string Email = "private@example.test";
    private const string Password = "  synthetic password 🔒  ";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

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
            var payload = new { email = $" {Email} " };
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
        using var weak = await client.PostAsJsonAsync(Route, new { email = Email, password = "short" }, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Contains("Request.Invalid", await weak.Content.ReadAsStringAsync(Cancellation));
    }

    [Fact]
    public async Task BindingAndMediaTypeErrors_AreSanitizedAndNotCached()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var invalid = await client.PostAsJsonAsync(Route, new { email = Email, password = new[] { Password } }, Cancellation);
        using var text = await client.PostAsync(Route, new StringContent(Password), Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, text.StatusCode);
        foreach (var response in new[] { invalid, text })
        {
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var body = await response.Content.ReadAsStringAsync(Cancellation);
            Assert.DoesNotContain(Email, body);
            Assert.DoesNotContain("synthetic password", body);
        }
    }

    [Fact]
    public async Task OpenApi_DescribesWriteOnlyInputAndEmptySuccess()
    {
        await using var factory = new ApiFactory();
        var document = factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var operation = document.Paths[Route].Operations![HttpMethod.Post];
        Assert.False(string.IsNullOrWhiteSpace(operation.Summary));
        var schema = operation.RequestBody!.Content!["application/json"].Schema!;
        Assert.Equal("email", Assert.Single(schema.Required!));
        Assert.False(schema.AdditionalPropertiesAllowed);
        Assert.True(schema.Properties!["email"].WriteOnly);
        Assert.Equal(new[] { "204", "400", "413", "415", "429", "500", "503" }, operation.Responses!.Keys.Order());
        Assert.True(operation.Responses["204"].Content is null or { Count: 0 });

        var request = new RegisterUserRequest { Email = Email };
        Assert.Equal("{}", JsonSerializer.Serialize(request));
        Assert.Equal(nameof(RegisterUserRequest), request.ToString());
    }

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

        using var response = await PostWithTrace(client, ConfirmationRoute, payload, traces, account.Id, code, token);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Cancellation));
        Assert.True(account.EmailConfirmed);
        using var replay = await PostWithTrace(client, ConfirmationRoute, payload, traces, account.Id, code, token);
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
            using var response = await PostWithTrace(client, ConfirmationRoute, new { userId, code = value },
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
        var operation = document.Paths[ConfirmationRoute].Operations![HttpMethod.Post];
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

    [Fact]
    public async Task ResendConfirmation_ReportsUnavailableStorageWithoutExposingTheAddress()
    {
        var traces = new CaptureActivities();
        var calls = new List<string>();
        var scheduler = new RegistrationStub
        {
            OnResend = (email, _) =>
            {
                calls.Add(email);
                return Task.FromResult(calls.Count == 1
                    ? Result.Success()
                    : Result.Failure(ConfirmationEmailErrors.SchedulingUnavailable));
            }
        };
        await using var factory = new ApiFactory();
        await using var host = ResendHost(factory, scheduler, traces);
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var payload = new { email = $" {Email} " };
            using var response = await PostWithTrace(client, ResendRoute, payload, traces, scheduler.Id);
            if (attempt == 1)
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
                continue;
            }
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(Cancellation));
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Null(response.Headers.Location);
            Assert.Null(response.Content.Headers.ContentType);
        }

        Assert.Equal(new[] { Email, Email }, calls);
        AssertSafe(FormatLogs(factory), scheduler.Id);
    }

    [Fact]
    public async Task ResendConfirmation_InvalidInputPreservesValidationErrorsWithoutEchoingValues()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var missing = await client.PostAsJsonAsync(ResendRoute, new { }, Cancellation);
        await AssertErrors(missing, RegistrationErrors.EmailRequired);

        var invalid = Email + "@invalid";
        using var malformed = await client.PostAsJsonAsync(ResendRoute, new { email = invalid }, Cancellation);
        await AssertErrors(malformed, RegistrationErrors.InvalidEmail);
        Assert.DoesNotContain(invalid, await malformed.Content.ReadAsStringAsync(Cancellation));
        Assert.DoesNotContain(Email, FormatLogs(factory));
    }

    [Fact]
    public async Task ResendConfirmation_ClientCancellationReachesScheduler()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new RegistrationStub
        {
            OnResend = async (_, token) =>
            {
                started.SetResult(token);
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                return Result.Success();
            }
        };
        await using var factory = new ApiFactory();
        await using var host = ResendHost(factory, scheduler);
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);

        var pending = client.PostAsJsonAsync(ResendRoute, new { email = Email }, caller.Token);
        var schedulerToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(schedulerToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ResendConfirmation_OpenApiDescribesOnlyWriteOnlyEmailAndEmptySuccess()
    {
        await using var factory = new ApiFactory();
        var document = factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var operation = document.Paths[ResendRoute].Operations![HttpMethod.Post];
        var schema = operation.RequestBody!.Content!["application/json"].Schema!;
        Assert.Equal("email", Assert.Single(schema.Required!));
        var email = Assert.Single(schema.Properties!);
        Assert.Equal("email", email.Key);
        Assert.True(email.Value.WriteOnly);
        Assert.Equal("email", email.Value.Format);
        Assert.Equal(new[] { "204", "400", "413", "415", "429", "500", "503" }, operation.Responses!.Keys.Order());
        Assert.True(operation.Responses["204"].Content is null or { Count: 0 });

        var request = new ResendEmailConfirmationRequest { Email = Email };
        Assert.Equal("{}", JsonSerializer.Serialize(request));
        Assert.Equal(nameof(ResendEmailConfirmationRequest), request.ToString());
    }

    private static WebApplicationFactory<Program> ResendHost(
        ApiFactory factory, IConfirmationEmailScheduler scheduler, CaptureActivities? traces = null) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(scheduler);
            if (traces is not null)
                services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(traces));
        }));

    private static async Task AssertErrors(HttpResponseMessage response, params Error[] expected)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancellation));
        Assert.Equal("ValidationError", body.RootElement.GetProperty("type").GetString());
        var errors = body.RootElement.GetProperty("errors").EnumerateArray();
        Assert.Equal(expected.Select(e => e.Code), errors.Select(e => e.GetProperty("code").GetString()));
    }

    private static WebApplicationFactory<Program> ConfirmationHost(
        ApiFactory factory, CaptureActivities traces) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            AccountActivationServiceTests.UseControlledManager(services);
            // Share the account across requests, keeping the manager and context scoped.
            services.AddSingleton(new ApplicationUser { Email = Email, RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1), SecurityStamp = Guid.NewGuid().ToString() });
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(traces));
        }));

    private static async Task<HttpResponseMessage> PostWithTrace(HttpClient client, string route, object payload,
        CaptureActivities traces, Guid id, params string[] sensitiveValues)
    {
        var traceId = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(payload) };
        request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");
        var response = await client.SendAsync(request, Cancellation);

        // TestServer can complete the response before OpenTelemetry publishes the finished span.
        bool Matches(Activity activity) => activity.TraceId == traceId && activity.Kind == ActivityKind.Server;
        for (var i = 0; i < 100 && !traces.Activities.Any(Matches); i++)
            await Task.Delay(10, Cancellation);

        var span = Assert.Single(traces.Activities, Matches);
        var telemetry = string.Join(" ", span.DisplayName, span.StatusDescription, string.Join(" ", span.TagObjects),
            string.Join(" ", span.Events.Select(e => e.Name + string.Join(" ", e.Tags))));
        var body = await response.Content.ReadAsStringAsync(Cancellation);
        AssertSafe(body + response.Headers + response.Content.Headers + telemetry, id, sensitiveValues);
        return response;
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
        var payload = new { email = Email };
        using var first = await client.PostAsJsonAsync(Route, payload, Cancellation);
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        using var rejected = await PostWithTrace(client, Route, new { email = Email, password = Password }, traces, registration.Id);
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

    private static string FormatLogs(ApiFactory factory)
    {
        using var logs = new StringWriter();
        var formatter = new CompactJsonFormatter();
        Assert.NotEmpty(factory.Sink.Events);
        foreach (var entry in factory.Sink.Events)
            formatter.Format(entry, logs);
        return logs.ToString();
    }

    private static void AssertSafe(string text, Guid id, params string[] sensitiveValues)
    {
        foreach (var value in sensitiveValues)
            Assert.False(text.Contains(value, StringComparison.Ordinal));
        foreach (var marker in new[] { Email, "synthetic password", id.ToString(), RegistrationErrors.AccountAlreadyExists.Code })
            Assert.False(text.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class RegistrationStub : IUserRegistrationService, IConfirmationEmailScheduler
    {
        public Guid Id { get; } = Guid.NewGuid();
        public Error Outcome { get; set; } = Error.None;
        public int Calls { get; private set; }
        public bool ReceivedExpectedEmail { get; private set; } = true;

        public Task<Result<RegisterUserResponse>> RegisterAsync(string email, CancellationToken token)
        {
            Calls++;
            ReceivedExpectedEmail &= email == Email;
            return Task.FromResult(Outcome == Error.None
                ? Result.Success(new RegisterUserResponse(Id))
                : Result.Failure<RegisterUserResponse>(Outcome));
        }

        public Func<string, CancellationToken, Task<Result>> OnResend { get; init; } =
            (_, _) => throw new NotSupportedException();

        public Task<Result> ScheduleResendAsync(string email, CancellationToken token) => OnResend(email, token);
    }
}
