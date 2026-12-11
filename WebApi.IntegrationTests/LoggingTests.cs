using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace WebApi.IntegrationTests;

public class LoggingTests
{
    [Fact]
    public async Task UnsupportedAccept_PreservesSafeProblemDetailsFallback()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/countries/{ApiFactory.FailureId}");
        request.Headers.Accept.ParseAdd("text/plain");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("An unexpected error occurred.", body.RootElement.GetProperty("detail").GetString());
        var error = Assert.Single(factory.Sink.Events, log => log.Exception is not null);
        Assert.Equal(Scalar(error, "RequestId"), body.RootElement.GetProperty("traceId").GetString());
        Assert.DoesNotContain("synthetic-secret", body.RootElement.GetRawText());
    }

    // Real HTTP routing and middleware run in memory; persistence is replaced at the host boundary.
    [Fact]
    public async Task Request_WritesOneStructuredCompletionWithoutPayloadOrQuery()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/countries?token=query-secret")
        {
            Content = JsonContent.Create(new { name = "body-secret" })
        };
        request.Headers.Authorization = new("Bearer", "header-secret");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(response.Headers.Location);

        var completion = Assert.Single(Completions(factory));
        Assert.Equal("POST", Scalar(completion, "RequestMethod"));
        Assert.Equal("api/countries", Scalar(completion, "RequestPath"));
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
    public async Task Exception_ReturnsGenericProblemDetailsAndOneCorrelatedException()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/countries/{ApiFactory.FailureId}");
        const string traceId = "0123456789abcdef0123456789abcdef";
        request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Internal Server Error", body.RootElement.GetProperty("title").GetString());
        Assert.Equal("An unexpected error occurred.", body.RootElement.GetProperty("detail").GetString());
        var problemTraceId = body.RootElement.GetProperty("traceId").GetString();
        var error = Assert.Single(factory.Sink.Events, log => log.Exception is not null);
        var exception = Assert.IsType<InvalidOperationException>(error.Exception);
        Assert.Equal(ApiFactory.SensitiveMessage, exception.Message);
        Assert.NotNull(exception.InnerException);
        Assert.NotNull(Scalar(error, "RequestId"));
        // The built-in ProblemDetails writer uses Activity.Id; retain that existing contract.
        Assert.Equal($"00-{error.TraceId}-{error.SpanId}-01", problemTraceId);
        Assert.NotEmpty(exception.StackTrace!);
        var completion = Assert.Single(Completions(factory));
        Assert.Equal(500, Scalar(completion, "StatusCode"));
        Assert.Equal(LogEventLevel.Error, completion.Level);
        Assert.Equal("api/countries/{id:guid}", Scalar(completion, "RequestPath"));
        Assert.Equal(Scalar(error, "RequestId"), Scalar(completion, "RequestId"));
        Assert.Equal(traceId, error.TraceId?.ToString());
        Assert.Equal(error.TraceId, completion.TraceId);
        Assert.Equal(error.SpanId, completion.SpanId);
        var json = body.RootElement.GetRawText();
        Assert.DoesNotContain("synthetic-secret", json);
        Assert.DoesNotContain("/private/customer", json);
        Assert.Null(completion.Exception);
        Assert.DoesNotContain(ApiFactory.FailureId.ToString(), Serialize([completion]));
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
        using var invalid = await client.PostAsJsonAsync("/api/countries", new { name = " " }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var missing = await client.GetAsync($"/api/countries/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var created = await client.PostAsJsonAsync("/api/countries", new { name = "Chile" }, TestContext.Current.CancellationToken);
        using var country = JsonDocument.Parse(await created.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var id = country.RootElement.GetProperty("id").GetGuid();
        using var person = await client.PostAsJsonAsync("/api/persons", new { name = "Francisco", lastName = "Bustos", countryId = id }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, person.StatusCode);
        using var conflict = await client.DeleteAsync($"/api/countries/{id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(5, Completions(factory).Length);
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
            firstClient.GetAsync($"/api/countries/{Guid.NewGuid()}", TestContext.Current.CancellationToken),
            secondClient.GetAsync($"/api/persons/{Guid.NewGuid()}", TestContext.Current.CancellationToken));
        foreach (var response in responses) response.Dispose();
        Assert.Same(staticLogger, Log.Logger);
        Assert.Equal("api/countries/{id:guid}", Scalar(Assert.Single(Completions(first)), "RequestPath"));
        Assert.Equal("api/persons/{id:guid}", Scalar(Assert.Single(Completions(second)), "RequestPath"));
        await first.DisposeAsync();
        using var afterDisposal = await secondClient.GetAsync($"/api/persons/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(2, Completions(second).Length);
        Assert.Same(staticLogger, Log.Logger);
    }

    [Fact]
    public async Task Configuration_FiltersInformationButRetainsErrors()
    {
        await using var factory = new ApiFactory("Warning");
        using var client = factory.CreateHttpsClient();
        using var missing = await client.GetAsync($"/api/countries/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Empty(Completions(factory));
        using var failure = await client.GetAsync($"/api/countries/{ApiFactory.FailureId}", TestContext.Current.CancellationToken);
        Assert.Equal(LogEventLevel.Error, Assert.Single(Completions(factory)).Level);
    }

    [Fact]
    public async Task CustomLog_PreservesTemplateAndStructuredProperties()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Example.OrderService");
        var personId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        logger.LogInformation("Person {PersonId} assigned to order {OrderId}", personId, orderId);
        var log = Assert.Single(factory.Sink.Events, entry => entry.Properties.ContainsKey("PersonId"));
        Assert.Equal("Person {PersonId} assigned to order {OrderId}", log.MessageTemplate.Text);
        Assert.Equal(personId, Scalar(log, "PersonId"));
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
