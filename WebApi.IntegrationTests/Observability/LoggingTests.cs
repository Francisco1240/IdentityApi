using Domain.Shared;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace WebApi.IntegrationTests;

public class LoggingTests
{
    [Fact]
    public async Task ListeningEvent_KeepsDiagnosticWithoutBindingAddress()
    {
        await using var factory = new ApiFactory();
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft.Hosting.Lifetime");
        logger.LogInformation("Now listening on: {address}", "http://192.0.2.7:8080");
        var entry = Assert.Single(factory.Sink.Events, e => e.Properties.ContainsKey("address"));
        Assert.Equal("[redacted]", Scalar(entry, "address"));
        Assert.DoesNotContain("192.0.2.7", Serialize([entry]));
    }

    [Fact]
    public async Task ForwardingDiagnostics_DoNotExposeUnknownPeersOrMalformedHeadersAtDebug()
    {
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ForwardedHeaders:Enabled", "true");
            builder.UseSetting("ForwardedHeaders:KnownProxies:0", "192.0.2.10");
            builder.UseSetting("Serilog:MinimumLevel:Override:Microsoft.AspNetCore.HttpOverrides", "Debug");
        });

        foreach (var peer in new[] { "192.0.2.99", "192.0.2.10" })
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = await host.Server.SendAsync(http =>
            {
                http.Response.OnCompleted(() =>
                {
                    completed.SetResult();
                    return Task.CompletedTask;
                });
                http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                http.Request.Scheme = "https";
                http.Request.Path = "/test/infrastructure/validation-errors";
                http.Request.Headers["X-Forwarded-For"] = "malformed-private-header";
                http.Request.Headers["X-Original-For"] = "original-private-header";
                http.Request.Headers.UserAgent = "private-agent";
            }, TestContext.Current.CancellationToken);
            Assert.Equal(400, result.Response.StatusCode);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }

        Assert.Equal(2, Completions(factory).Length);
        var json = Serialize(factory.Sink.Events);
        foreach (var marker in new[] { "192.0.2.", "private-header", "private-agent" })
            Assert.DoesNotContain(marker, json);
    }

    [Theory]
    [InlineData(ErrorType.Validation, 400, "Validation Error")]
    [InlineData(ErrorType.Unauthorized, 401, "Unauthorized")]
    [InlineData(ErrorType.Forbidden, 403, "Forbidden")]
    [InlineData(ErrorType.NotFound, 404, "Not Found")]
    [InlineData(ErrorType.Conflict, 409, "Conflict")]
    public async Task ClientErrors_PreserveProblemDetails(ErrorType type, int status, string title)
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync($"/test/infrastructure/errors/{type}", TestContext.Current.CancellationToken);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var problem = body.RootElement;
        Assert.Equal(status, problem.GetProperty("status").GetInt32());
        Assert.Equal(title, problem.GetProperty("title").GetString());
        Assert.Equal("Public.Code", problem.GetProperty("type").GetString());
        Assert.Equal("Public message.", problem.GetProperty("detail").GetString());
        Assert.Equal(JsonValueKind.Null, problem.GetProperty("errors").ValueKind);
        var completion = Assert.Single(Completions(factory));
        Assert.Equal(LogEventLevel.Information, completion.Level);
        AssertCorrelated(problem, completion);
    }

    [Fact]
    public async Task ValidationResult_PreservesBothErrorsInOrder()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/test/infrastructure/validation-errors", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var problem = body.RootElement;
        Assert.Equal("ValidationError", problem.GetProperty("type").GetString());
        var errors = problem.GetProperty("errors");
        Assert.Equal(2, errors.GetArrayLength());
        Assert.Equal("Registration.EmailRequired", errors[0].GetProperty("code").GetString());
        Assert.Equal("Email is required.", errors[0].GetProperty("message").GetString());
        Assert.Equal("Registration.PasswordRequired", errors[1].GetProperty("code").GetString());
        Assert.Equal("Password is required.", errors[1].GetProperty("message").GetString());
        var completion = Assert.Single(Completions(factory));
        AssertCorrelated(problem, completion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"name\":\"body-secret\",\"private-field\":")]
    [InlineData("{\"name\":{\"private-field\":\"body-secret\"}}")]
    public async Task InvalidModelState_ReturnsOnlyCorrelatedGenericProblemDetails(string input)
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var content = new StringContent(input, System.Text.Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/test/infrastructure", content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var body = JsonDocument.Parse(json);
        var problem = body.RootElement;
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        Assert.Equal("Request.Invalid", problem.GetProperty("type").GetString());
        Assert.Equal("Validation Error", problem.GetProperty("title").GetString());
        Assert.Equal("The request is invalid.", problem.GetProperty("detail").GetString());
        Assert.False(problem.TryGetProperty("errors", out _));
        var completion = Assert.Single(Completions(factory));
        AssertCorrelated(problem, completion);
        Assert.DoesNotContain(factory.Sink.Events, log => log.Exception is not null);
        var logs = Serialize(factory.Sink.Events);
        foreach (var marker in new[] { "body-secret", "private-field", "JsonException", "BytePositionInLine" })
        {
            Assert.DoesNotContain(marker, json);
            Assert.DoesNotContain(marker, logs);
        }
    }

    [Theory]
    [InlineData("errors/Failure")]
    [InlineData("errors/None")] // Unmapped type. Error rejects undefined enum values.
    [InlineData("registration-failure")]
    public async Task ServerFailures_ReturnOnlyGenericDetailsAndCorrelateWithoutExceptions(string path)
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/test/infrastructure/{path}");
        const string traceId = "0123456789abcdef0123456789abcdef";
        request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var body = JsonDocument.Parse(json);
        var problem = body.RootElement;
        Assert.Equal(500, problem.GetProperty("status").GetInt32());
        Assert.Equal("Internal Server Error", problem.GetProperty("title").GetString());
        Assert.Equal("An unexpected error occurred.", problem.GetProperty("detail").GetString());
        Assert.False(problem.TryGetProperty("errors", out _));

        var completion = Assert.Single(Completions(factory));
        Assert.Equal(LogEventLevel.Error, completion.Level);
        Assert.Equal(500, Scalar(completion, "StatusCode"));
        Assert.Equal(traceId, completion.TraceId?.ToString());
        Assert.Equal($"00-{traceId}-{completion.SpanId}-01", problem.GetProperty("traceId").GetString());
        Assert.DoesNotContain(factory.Sink.Events, log => log.Exception is not null);

        var logs = Serialize(factory.Sink.Events);
        string[] internalDetails =
        [
            "Internal.DatabaseFailure", "synthetic-secret", "/private/customer",
            "Registration.Failed", "Registration could not be completed."
        ];
        foreach (var marker in internalDetails)
        {
            Assert.DoesNotContain(marker, json);
            Assert.DoesNotContain(marker, logs);
        }
    }

    [Fact]
    public async Task UnsupportedAccept_PreservesSafeProblemDetailsFallback()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/test/infrastructure/{ApiFactory.FailureId}");
        request.Headers.Accept.ParseAdd("text/plain");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("An unexpected error occurred.", body.RootElement.GetProperty("detail").GetString());
        var error = Assert.Single(factory.Sink.Events, log => log.Properties.ContainsKey("ExceptionType"));
        Assert.DoesNotContain(factory.Sink.Events, log => log.Exception is not null);
        Assert.Equal(Scalar(error, "RequestId"), body.RootElement.GetProperty("traceId").GetString());
        Assert.DoesNotContain("synthetic-secret", body.RootElement.GetRawText());
    }

    // Real HTTP routing and middleware run in memory with a test-only controller.
    [Fact]
    public async Task Request_WritesOneStructuredCompletionWithoutPayloadOrQuery()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/test/infrastructure?token=query-secret")
        {
            Content = JsonContent.Create(new { name = "body-secret" })
        };
        request.Headers.Authorization = new("Bearer", "header-secret");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(response.Headers.Location);

        var completion = Assert.Single(Completions(factory));
        Assert.Equal("POST", Scalar(completion, "RequestMethod"));
        Assert.Equal("test/infrastructure", Scalar(completion, "RequestPath"));
        Assert.Equal(201, Scalar(completion, "StatusCode"));
        Assert.IsType<double>(Scalar(completion, "Elapsed"));
        Assert.NotNull(Scalar(completion, "RequestId"));
        Assert.NotNull(completion.TraceId);
        Assert.NotNull(completion.SpanId);
        Assert.Equal(LogEventLevel.Information, completion.Level);
        Assert.Null(completion.Exception);
        var json = Serialize(factory.Sink.Events);
        Assert.DoesNotContain("query-secret", json);
        Assert.DoesNotContain("body-secret", json);
        Assert.DoesNotContain("header-secret", json);
        using var parsed = JsonDocument.Parse(Serialize([completion]));
        Assert.Equal("IdentityApi", parsed.RootElement.GetProperty("Application").GetString());
    }

    [Fact]
    public async Task Exception_ReturnsGenericProblemDetailsAndOneSafeCorrelatedDiagnostic()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/test/infrastructure/{ApiFactory.FailureId}");
        const string traceId = "0123456789abcdef0123456789abcdef";
        request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Internal Server Error", body.RootElement.GetProperty("title").GetString());
        Assert.Equal("An unexpected error occurred.", body.RootElement.GetProperty("detail").GetString());
        var problemTraceId = body.RootElement.GetProperty("traceId").GetString();
        var error = Assert.Single(factory.Sink.Events, log => log.Properties.ContainsKey("ExceptionType"));
        Assert.Equal(LogEventLevel.Error, error.Level);
        Assert.Equal(nameof(InvalidOperationException), Scalar(error, "ExceptionType"));
        Assert.Equal("test/infrastructure/{id:guid}", Scalar(error, "RequestPath"));
        Assert.DoesNotContain(factory.Sink.Events, log => log.Exception is not null);
        Assert.NotNull(Scalar(error, "RequestId"));
        // The built-in ProblemDetails writer uses Activity.Id; retain that existing contract.
        Assert.Equal($"00-{error.TraceId}-{error.SpanId}-01", problemTraceId);
        var completion = Assert.Single(Completions(factory));
        Assert.Equal(500, Scalar(completion, "StatusCode"));
        Assert.Equal(LogEventLevel.Error, completion.Level);
        Assert.Equal("test/infrastructure/{id:guid}", Scalar(completion, "RequestPath"));
        Assert.Equal(Scalar(error, "RequestId"), Scalar(completion, "RequestId"));
        Assert.Equal(traceId, error.TraceId?.ToString());
        Assert.Equal(error.TraceId, completion.TraceId);
        Assert.Equal(error.SpanId, completion.SpanId);
        var json = body.RootElement.GetRawText();
        var logs = Serialize(factory.Sink.Events);
        foreach (var marker in new[] { "synthetic-secret", "/private/customer", "inner-synthetic-secret", "InfrastructureController.Get(" })
        {
            Assert.DoesNotContain(marker, json);
            Assert.DoesNotContain(marker, logs);
        }
        Assert.Null(completion.Exception);
        Assert.DoesNotContain(ApiFactory.FailureId.ToString(), logs);
    }

    [Fact]
    public async Task UnmatchedPath_DoesNotExposePathSegments()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/private-path-secret?token=query-secret", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("[unmatched]", Scalar(Assert.Single(Completions(factory)), "RequestPath"));
        Assert.DoesNotContain("private-path-secret", Serialize(factory.Sink.Events));
        Assert.DoesNotContain("query-secret", Serialize(factory.Sink.Events));
    }

    [Fact]
    public async Task ExpectedFailures_Preserve400404409WithoutExceptionEvents()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var invalid = await client.PostAsJsonAsync("/test/infrastructure", new { name = " " }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var missing = await client.GetAsync($"/test/infrastructure/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var conflict = await client.DeleteAsync($"/test/infrastructure/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(3, Completions(factory).Length);
        Assert.All(Completions(factory), log => Assert.Equal(LogEventLevel.Information, log.Level));
        Assert.DoesNotContain(factory.Sink.Events, log => log.Exception is not null);
    }

    [Fact]
    public async Task ConcurrentHosts_DoNotShareLogsOrReplaceStaticLogger()
    {
        var staticLogger = Log.Logger;
        await using var first = new ApiFactory();
        await using var second = new ApiFactory();
        using var firstClient = first.CreateHttpsClient();
        using var secondClient = second.CreateHttpsClient();
        var responses = await Task.WhenAll(
            firstClient.GetAsync($"/test/infrastructure/{Guid.NewGuid()}", TestContext.Current.CancellationToken),
            secondClient.PostAsJsonAsync("/test/infrastructure", new { name = "second-host" }, TestContext.Current.CancellationToken));
        foreach (var response in responses) response.Dispose();
        Assert.Same(staticLogger, Log.Logger);
        Assert.Equal("test/infrastructure/{id:guid}", Scalar(Assert.Single(Completions(first)), "RequestPath"));
        Assert.Equal("test/infrastructure", Scalar(Assert.Single(Completions(second)), "RequestPath"));
        await first.DisposeAsync();
        using var afterDisposal = await secondClient.GetAsync($"/test/infrastructure/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(2, Completions(second).Length);
        Assert.Same(staticLogger, Log.Logger);
    }

    [Fact]
    public async Task Configuration_FiltersInformationButRetainsErrors()
    {
        await using var factory = new ApiFactory("Warning");
        using var client = factory.CreateHttpsClient();
        using var missing = await client.GetAsync($"/test/infrastructure/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Empty(Completions(factory));
        using var failure = await client.GetAsync($"/test/infrastructure/{ApiFactory.FailureId}", TestContext.Current.CancellationToken);
        Assert.Equal(LogEventLevel.Error, Assert.Single(Completions(factory)).Level);
    }

    [Fact]
    public async Task CustomLog_PreservesTemplateAndStructuredProperties()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Example.OrderService");
        var itemId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        logger.LogInformation("Item {ItemId} assigned to order {OrderId}", itemId, orderId);
        var log = Assert.Single(factory.Sink.Events, entry => entry.Properties.ContainsKey("ItemId"));
        Assert.Equal("Item {ItemId} assigned to order {OrderId}", log.MessageTemplate.Text);
        Assert.Equal(itemId, Scalar(log, "ItemId"));
        Assert.Equal(orderId, Scalar(log, "OrderId"));
        Assert.Equal("Example.OrderService", Scalar(log, "SourceContext"));
    }

    [Fact]
    public async Task LoggingScope_PreservesStructuredProperties()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Example.OrderService");
        var orderId = Guid.NewGuid();
        using (logger.BeginScope(new Dictionary<string, object> { ["OrderId"] = orderId }))
        {
            logger.LogInformation("Order processing started");
        }
        logger.LogInformation("Outside order scope");
        var scoped = Assert.Single(factory.Sink.Events, entry => entry.MessageTemplate.Text == "Order processing started");
        Assert.Equal(orderId, Scalar(scoped, "OrderId"));
        var outside = Assert.Single(factory.Sink.Events, entry => entry.MessageTemplate.Text == "Outside order scope");
        Assert.False(outside.Properties.ContainsKey("OrderId"));
    }

    private static void AssertCorrelated(JsonElement problem, LogEvent completion)
    {
        Assert.True(ActivityContext.TryParse(problem.GetProperty("traceId").GetString(), null, out var context));
        Assert.Equal(completion.TraceId, context.TraceId);
        Assert.Equal(completion.SpanId, context.SpanId);
    }

    private static LogEvent[] Completions(ApiFactory factory) => factory.Sink.Events
        .Where(log => log.Properties.ContainsKey("Elapsed")).ToArray();

    private static object? Scalar(LogEvent logEvent, string name) =>
        Assert.IsType<ScalarValue>(logEvent.Properties[name]).Value;

    private static string Serialize(IEnumerable<LogEvent> events)
    {
        using var writer = new StringWriter();
        var formatter = new CompactJsonFormatter();
        foreach (var log in events) formatter.Format(log, writer);
        return writer.ToString();
    }
}
