using System.Diagnostics;
using System.Net;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class TelemetryTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task CountryQuery_EmitsPostgreSqlChildOfHttpTrace()
    {
        using var client = fixture.CreateClient();
        var traceId = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/countries/{Guid.NewGuid()}");
        request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var server = Assert.Single(fixture.Traces.Activities,
            a => a.TraceId == traceId && a.Kind == ActivityKind.Server);
        Assert.Contains(fixture.Traces.Activities, a => a.TraceId == traceId &&
            a.Source.Name == "Npgsql" && a.Kind == ActivityKind.Client &&
            a.ParentSpanId == server.SpanId && Equals(a.GetTagItem("db.system.name"), "postgresql"));
    }
}
