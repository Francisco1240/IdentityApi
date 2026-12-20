using System.Diagnostics;
using System.Net;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class TelemetryTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    [Fact]
    public async Task DatabaseQuery_EmitsPostgreSqlChildOfHttpTrace()
    {
        using var client = Api.CreateClient();
        var traceId = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/test/infrastructure/database");
        request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var server = await Api.Traces.SingleServerSpanAsync(traceId, TestContext.Current.CancellationToken);
        Assert.Contains(Api.Traces.Activities, a => a.TraceId == traceId &&
            a.Source.Name == "Npgsql" && a.Kind == ActivityKind.Client &&
            a.ParentSpanId == server.SpanId && Equals(a.GetTagItem("db.system.name"), "postgresql"));
    }
}
