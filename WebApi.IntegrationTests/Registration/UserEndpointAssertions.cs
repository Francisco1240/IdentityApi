using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Application.Users.RegisterUser;
using Domain.Shared;
using Serilog.Formatting.Compact;

namespace WebApi.IntegrationTests.Registration;

internal static class UserEndpointAssertions
{
    internal const string TestEmail = "private@example.test";
    internal const string Password = "  synthetic password 🔒  ";
    internal static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    internal static async Task AssertErrors(HttpResponseMessage response, params Error[] expected)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancellation));
        Assert.Equal("ValidationError", body.RootElement.GetProperty("type").GetString());
        var errors = body.RootElement.GetProperty("errors").EnumerateArray();
        Assert.Equal(expected.Select(e => e.Code), errors.Select(e => e.GetProperty("code").GetString()));
    }

    internal static async Task<HttpResponseMessage> PostWithTrace(HttpClient client, string route, object payload,
        CaptureActivities traces, Guid id, params string[] sensitiveValues)
    {
        var traceId = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(payload) };
        request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");
        var response = await client.SendAsync(request, Cancellation);

        var span = await traces.SingleServerSpanAsync(traceId, Cancellation);
        var telemetry = string.Join(" ", span.DisplayName, span.StatusDescription, string.Join(" ", span.TagObjects),
            string.Join(" ", span.Events.Select(e => e.Name + string.Join(" ", e.Tags))));
        var body = await response.Content.ReadAsStringAsync(Cancellation);
        AssertSafe(body + response.Headers + response.Content.Headers + telemetry, id, sensitiveValues);
        return response;
    }

    internal static string FormatLogs(ApiFactory factory)
    {
        using var logs = new StringWriter();
        var formatter = new CompactJsonFormatter();
        Assert.NotEmpty(factory.Sink.Events);
        foreach (var entry in factory.Sink.Events)
            formatter.Format(entry, logs);
        return logs.ToString();
    }

    internal static void AssertSafe(string text, Guid id, params string[] sensitiveValues)
    {
        foreach (var value in sensitiveValues)
            Assert.False(text.Contains(value, StringComparison.Ordinal));
        foreach (var marker in new[] { TestEmail, "synthetic password", id.ToString(), RegistrationErrors.AccountAlreadyExists.Code })
            Assert.False(text.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }
}
