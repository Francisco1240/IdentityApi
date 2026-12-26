using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Application.Abstractions.Email;
using Application.Users.RegisterUser;
using Domain.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;
using Swashbuckle.AspNetCore.Swagger;
using WebApi.Contracts.Users;
using static WebApi.IntegrationTests.Registration.UserEndpointAssertions;

namespace WebApi.IntegrationTests;

public sealed class ResendConfirmationEndpointTests
{
    private const string Route = "/api/users/resend-confirmation";

    [Fact]
    public async Task ResendConfirmation_ReportsUnavailableStorageWithoutExposingTheAddress()
    {
        var traces = new CaptureActivities();
        var calls = new List<string>();
        var scheduler = new SchedulerStub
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
            var payload = new { email = $" {TestEmail} " };
            using var response = await PostWithTrace(client, Route, payload, traces, scheduler.Id);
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

        Assert.Equal(new[] { TestEmail, TestEmail }, calls);
        AssertSafe(FormatLogs(factory), scheduler.Id);
    }

    [Fact]
    public async Task ResendConfirmation_InvalidInputPreservesValidationErrorsWithoutEchoingValues()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var missing = await client.PostAsJsonAsync(Route, new { }, Cancellation);
        await AssertErrors(missing, RegistrationErrors.EmailRequired);

        var invalid = TestEmail + "@invalid";
        using var malformed = await client.PostAsJsonAsync(Route, new { email = invalid }, Cancellation);
        await AssertErrors(malformed, RegistrationErrors.InvalidEmail);
        Assert.DoesNotContain(invalid, await malformed.Content.ReadAsStringAsync(Cancellation));
        Assert.DoesNotContain(TestEmail, FormatLogs(factory));
    }

    [Fact]
    public async Task ResendConfirmation_ClientCancellationReachesScheduler()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new SchedulerStub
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

        var pending = client.PostAsJsonAsync(Route, new { email = TestEmail }, caller.Token);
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
        var operation = document.Paths[Route].Operations![HttpMethod.Post];
        var schema = operation.RequestBody!.Content!["application/json"].Schema!;
        Assert.Equal("email", Assert.Single(schema.Required!));
        var email = Assert.Single(schema.Properties!);
        Assert.Equal("email", email.Key);
        Assert.True(email.Value.WriteOnly);
        Assert.Equal("email", email.Value.Format);
        Assert.Equal(new[] { "204", "400", "413", "415", "429", "500", "503" }, operation.Responses!.Keys.Order());
        Assert.True(operation.Responses["204"].Content is null or { Count: 0 });

        var request = new ResendEmailConfirmationRequest { Email = TestEmail };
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

    private sealed class SchedulerStub : IConfirmationEmailScheduler
    {
        public Guid Id { get; } = Guid.NewGuid();
        public required Func<string, CancellationToken, Task<Result>> OnResend { get; init; }

        public Task<Result> ScheduleResendAsync(string email, CancellationToken token) => OnResend(email, token);
    }
}
