using Application.Abstractions.Identity;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Application.Users.RegisterUser;
using Domain.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using WebApi.RateLimiting;

namespace WebApi.IntegrationTests;

public sealed class RateLimitingTests
{
    private const string Register = "/api/users/register";
    private const string Confirm = "/api/users/activate";
    private const string Resend = "/api/users/resend-confirmation";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(Register, 5)]
    [InlineData(Confirm, 30)]
    [InlineData(Resend, 10)]
    public async Task InvalidRequestsConsumeOnlyTheirEndpointAndPeerQuota(string route, int permits)
    {
        await using var factory = new ApiFactory();
        async Task<int> Send(string path, string address, string forwarded = "192.0.2.10")
        {
            var response = await factory.Server.SendAsync(http =>
            {
                http.Request.Scheme = "https";
                http.Request.Method = "POST";
                http.Request.Path = path;
                http.Request.ContentType = "application/json";
                http.Request.ContentLength = 0;
                http.Request.Headers["X-Forwarded-For"] = forwarded;
                http.Connection.RemoteIpAddress = IPAddress.Parse(address);
            }, Cancellation);
            return response.Response.StatusCode;
        }

        for (var i = 0; i < permits; i++)
            Assert.Equal(400, await Send(route, "192.0.2.1"));
        Assert.Equal(429, await Send(route, "::ffff:192.0.2.1", "192.0.2.11"));
        Assert.Equal(400, await Send(route, "192.0.2.2"));
        Assert.Equal(400, await Send(route == Register ? Confirm : Register, "192.0.2.1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BodyLimitAcceptsExactly16KiBAndRejectsOneMoreByte(bool knownLength)
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        async Task<HttpResponseMessage> Send(int bytes)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Confirm)
            {
                Content = new StringContent("{}".PadRight(bytes), Encoding.UTF8, "application/json")
            };
            if (!knownLength)
                request.Headers.TransferEncodingChunked = true;
            return await client.SendAsync(request, Cancellation);
        }

        using var accepted = await Send(16384);
        Assert.Equal(HttpStatusCode.BadRequest, accepted.StatusCode);
        using var rejected = await Send(16385);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
        Assert.True(rejected.Headers.CacheControl?.NoStore);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData(1, HttpStatusCode.TooManyRequests)]
    [InlineData(2, HttpStatusCode.BadRequest)]
    public async Task HeldRegistration_RespectsBothConcurrencyLimitsAndExemptsHealth(
        int total, HttpStatusCode expectedConfirm)
    {
        var registration = new HeldRegistration();
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:MaxConcurrentRequests", total.ToString());
            builder.UseSetting("RateLimiting:MaxConcurrentRegistrations", "1");
            builder.UseSetting("RateLimiting:MaxConcurrentActivations", "1");
            builder.ConfigureTestServices(services => services.AddSingleton<IUserRegistrationService>(registration));
        });
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var pending = client.PostAsJsonAsync(Register,
            new { email = "user@example.test" }, Cancellation);
        try
        {
            await registration.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
            using var blocked = await client.PostAsJsonAsync(Register, new { }, Cancellation);
            Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
            Assert.Null(blocked.Headers.RetryAfter);
            using var confirm = await client.PostAsJsonAsync(Confirm, new { }, Cancellation);
            Assert.Equal(expectedConfirm, confirm.StatusCode);
            foreach (var path in new[] { "/health/live", "/health/ready" })
            {
                using var health = await client.GetAsync(path, Cancellation);
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            }
        }
        finally
        {
            registration.Release.TrySetResult();
        }
        using var completed = await pending;
        Assert.Equal(HttpStatusCode.NoContent, completed.StatusCode);
        using var next = await client.PostAsJsonAsync(Register, new { }, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, next.StatusCode);
    }

    [Fact]
    public async Task HeldActivation_OnlyBlocksOtherActivations()
    {
        var service = new HeldActivation();
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:MaxConcurrentActivations", "1");
            builder.ConfigureTestServices(services => services.AddSingleton<IAccountActivationService>(service));
        });
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var pending = client.PostAsJsonAsync(Confirm, new { userId = Guid.NewGuid(), code = "code", password = "value" }, Cancellation);
        try
        {
            await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
            using var blocked = await client.PostAsJsonAsync(Confirm, new { }, Cancellation);
            Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
            using var other = await client.PostAsJsonAsync(Register, new { }, Cancellation);
            Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        }
        finally
        {
            service.Release.TrySetResult();
        }
        using var completed = await pending;
        Assert.Equal(HttpStatusCode.NoContent, completed.StatusCode);
    }

    private sealed class HeldActivation : IAccountActivationService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Result> ActivateAsync(Guid userId, string code, string? password, CancellationToken token)
        {
            Started.SetResult();
            await Release.Task.WaitAsync(token);
            return Result.Success();
        }
    }

    [Theory]
    [InlineData("MaxConcurrentActivations", "0")]
    [InlineData("Register:PermitLimit", "0")]
    [InlineData("ActivateAccount:WindowMinutes", "-1")]
    [InlineData("MaxConcurrentRegistrations", "33")]
    public async Task InvalidLimitsPreventStartup(string option, string value)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        builder.Configuration[$"RateLimiting:{option}"] = value;
        builder.Services.AddUserRateLimiting();
        using var host = builder.Build();
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Cancellation));
        Assert.Equal(typeof(UserRequestLimits), error.OptionsType);
        Assert.Equal("Invalid user request limits.", Assert.Single(error.Failures));
    }

    private sealed class HeldRegistration : IUserRegistrationService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Result<RegisterUserResponse>> RegisterAsync(string email, CancellationToken token)
        {
            Started.SetResult();
            await Release.Task.WaitAsync(token);
            return Result.Failure<RegisterUserResponse>(RegistrationErrors.AccountAlreadyExists);
        }
    }
}
