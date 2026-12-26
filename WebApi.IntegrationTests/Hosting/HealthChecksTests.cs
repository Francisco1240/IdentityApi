using System.Net;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog.Events;

namespace WebApi.IntegrationTests;

public class HealthChecksTests
{
    [Fact]
    public async Task Live_ReturnsNativeHealthyResponse()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Live_DoesNotExecuteDatabaseCheck()
    {
        // An unavailable dependency must not make the process appear dead.
        await using var factory = new ApiFactory(databaseHealth: () => throw new InvalidOperationException());
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, factory.DatabaseHealthCalls);
    }

    [Fact]
    public async Task Ready_ExecutesDatabaseCheckAndReturnsHealthy()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, factory.DatabaseHealthCalls);
    }

    [Fact]
    public async Task Ready_UnavailableDatabaseReturns503WithoutDetails()
    {
        await using var factory = new ApiFactory(databaseHealth: () => HealthCheckResult.Unhealthy("private database detail"));
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, factory.DatabaseHealthCalls);
    }

    [Fact]
    public async Task Ready_ThrownExceptionReturnsNative503WithoutExceptionMessage()
    {
        // The health-check framework owns failures; they are not converted into HTTP 500.
        await using var factory = new ApiFactory(databaseHealth: () => throw new InvalidOperationException("private connection detail"));
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Unhealthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, factory.DatabaseHealthCalls);
    }

    [Fact]
    public async Task HealthyProbes_LogAtDebugAndAreFilteredAtInformation()
    {
        await using var debugFactory = new ApiFactory("Debug");
        using var debugClient = debugFactory.CreateHttpsClient();
        await using var defaultFactory = new ApiFactory();
        using var defaultClient = defaultFactory.CreateHttpsClient();
        foreach (var path in new[] { "/health/live", "/health/ready" })
        {
            using var debugResponse = await debugClient.GetAsync(path, TestContext.Current.CancellationToken);
            using var defaultResponse = await defaultClient.GetAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, debugResponse.StatusCode);
            Assert.Equal(HttpStatusCode.OK, defaultResponse.StatusCode);
        }
        var completions = debugFactory.Sink.Events.Where(log => log.Properties.ContainsKey("Elapsed")).ToArray();
        Assert.Equal(2, completions.Length);
        Assert.All(completions, log => Assert.Equal(LogEventLevel.Debug, log.Level));
        Assert.DoesNotContain(defaultFactory.Sink.Events, log => log.Properties.ContainsKey("Elapsed"));

        // A nonexistent route with the same prefix must not be hidden by the probe policy.
        using var missing = await defaultClient.GetAsync("/health/unknown", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(LogEventLevel.Information,
            Assert.Single(defaultFactory.Sink.Events, log => log.Properties.ContainsKey("Elapsed")).Level);
    }

    [Fact]
    public async Task UnhealthyProbe_LogsErrorCompletionWithCorrelation()
    {
        await using var factory = new ApiFactory(databaseHealth: () => HealthCheckResult.Unhealthy());
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/ready");
        const string traceId = "0123456789abcdef0123456789abcdef";
        request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var completion = Assert.Single(factory.Sink.Events, log => log.Properties.ContainsKey("Elapsed"));
        Assert.Equal(LogEventLevel.Error, completion.Level);
        Assert.Equal(503, Assert.IsType<ScalarValue>(completion.Properties["StatusCode"]).Value);
        Assert.Equal("/health/ready", Assert.IsType<ScalarValue>(completion.Properties["RequestPath"]).Value);
        Assert.False(string.IsNullOrEmpty(Assert.IsType<ScalarValue>(completion.Properties["RequestId"]).Value as string));
        Assert.Equal(traceId, completion.TraceId?.ToString());
        Assert.NotNull(completion.SpanId);
    }
}
