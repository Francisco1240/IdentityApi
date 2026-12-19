using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Persistence.Email;

namespace WebApi.IntegrationTests;

public sealed class TelemetryTests
{
    [Fact]
    public async Task NpgsqlFailure_RedactsExceptionEventsAndNonServerStatusBeforeExport()
    {
        var capture = new CaptureActivities();
        await using var original = new ApiFactory();
        await using var host = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(capture))));
        _ = host.Services.GetRequiredService<TracerProvider>();
        using var source = new ActivitySource("Npgsql");
        using var span = source.StartActivity("query", ActivityKind.Client);
        Assert.NotNull(span);
        span.SetTag("db.query.text", "SELECT 'private-marker'");
        span.AddException(new IOException("private-marker"));
        span.SetStatus(ActivityStatusCode.Error, "private-marker");
        span.Stop();

        var captured = Assert.Single(capture.Activities, a => a == span);
        Assert.Equal(ActivityStatusCode.Error, captured.Status);
        Assert.DoesNotContain("private-marker", captured.StatusDescription);
        Assert.Null(captured.GetTagItem("db.query.text"));
        var tags = Assert.Single(captured.Events).Tags.ToDictionary();
        Assert.Equal(typeof(IOException).FullName, tags["exception.type"]);
        Assert.DoesNotContain("private-marker", string.Join(" ", tags));
    }

    [Fact]
    public async Task HttpTrace_PreservesIncomingContextAndCorrelatesWithSerilog()
    {
        var capture = new CaptureActivities();
        await using var original = new ApiFactory();
        await using var factory = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(capture))));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var traceId = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/test/infrastructure/{Guid.NewGuid()}");
        request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var span = await capture.SingleServerSpanAsync(traceId, TestContext.Current.CancellationToken);
        Assert.Equal("GET", span.GetTagItem("http.request.method"));
        Assert.Equal("test/infrastructure/{id:guid}", span.GetTagItem("http.route"));
        Assert.Equal("0123456789abcdef", span.ParentSpanId.ToString());
        var completion = Assert.Single(original.Sink.Events, e => e.TraceId == traceId &&
            e.Properties.ContainsKey("RequestMethod"));
        Assert.Equal(span.SpanId, completion.SpanId);
        Assert.Null(completion.Exception);
    }

    [Fact]
    public async Task HttpErrors_KeepStatusAndRouteWithoutRawInputOrExceptionDetails()
    {
        var capture = new CaptureActivities();
        await using var original = new ApiFactory();
        await using var factory = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(capture))));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

        foreach (var (path, status, route) in new[]
        {
            ("errors/binding-secret", 400, "test/infrastructure/errors/{type}"),
            (ApiFactory.FailureId.ToString(), 500, "test/infrastructure/{id:guid}")
        })
        {
            var traceId = ActivityTraceId.CreateRandom();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/test/infrastructure/{path}?token=query-secret");
            request.Headers.Add("traceparent", $"00-{traceId}-0123456789abcdef-01");
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

            Assert.Equal(status, (int)response.StatusCode);
            var span = await capture.SingleServerSpanAsync(traceId, TestContext.Current.CancellationToken);
            Assert.Equal(route, span.GetTagItem("http.route"));
            Assert.Null(span.GetTagItem("url.path"));
            Assert.Null(span.GetTagItem("url.query"));
            Assert.Equal(status, Convert.ToInt32(span.GetTagItem("http.response.status_code")));
            var data = string.Join(" ", span.DisplayName, span.StatusDescription, string.Join(" ", span.TagObjects),
                string.Join(" ", span.Events.Select(e => e.Name + string.Join(" ", e.Tags))));
            var json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            foreach (var marker in new[] { "binding-secret", ApiFactory.FailureId.ToString(), "query-secret",
                         "synthetic-secret", "/private/customer", "exception.stacktrace" })
            {
                Assert.DoesNotContain(marker, data);
                Assert.DoesNotContain(marker, json);
            }
        }
    }

    [Fact]
    public async Task Metrics_CollectNativeHttpAndRuntimeMeasurementsWithoutOtlp()
    {
        var capture = new CaptureMetricNames();
        await using var original = new ApiFactory();
        await using var factory = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddReader(
                new BaseExportingMetricReader(capture)))));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

        using var response = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        ConfirmationEmailMetrics.CleanupFinished(TimeSpan.FromMilliseconds(30), succeeded: true);
        ConfirmationEmailMetrics.CleanupFinished(TimeSpan.FromMilliseconds(50), succeeded: false);
        Assert.True(factory.Services.GetRequiredService<MeterProvider>().ForceFlush(5000));
        Assert.Contains("http.server.request.duration", capture.Names);
        Assert.Contains("dotnet.process.memory.working_set", capture.Names);
        Assert.Contains("identity.activation.cleanup.duration", capture.Names);
        Assert.Contains("success", capture.CleanupOutcomes);
        Assert.Contains("failed", capture.CleanupOutcomes);
    }

    private sealed class CaptureMetricNames : BaseExporter<Metric>
    {
        public ConcurrentBag<string> Names { get; } = [];
        public ConcurrentBag<string> CleanupOutcomes { get; } = [];
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                Names.Add(metric.Name);
                if (metric.Name != "identity.activation.cleanup.duration" || metric.Unit != "s")
                    continue;
                foreach (ref readonly var point in metric.GetMetricPoints())
                    foreach (var tag in point.Tags)
                        if (tag.Key == "outcome" && tag.Value is string value)
                            CleanupOutcomes.Add(value);
            }
            return ExportResult.Success;
        }
    }
}

// Processors belong to their test host; assertions select a unique trace to exclude concurrent traffic.
internal sealed class CaptureActivities : BaseProcessor<Activity>
{
    public ConcurrentBag<Activity> Activities { get; } = [];

    public async Task<Activity> SingleServerSpanAsync(ActivityTraceId traceId, CancellationToken cancellationToken)
    {
        // TestServer can complete the response before the server activity reaches OnEnd.
        bool Matches(Activity span) => span.TraceId == traceId && span.Kind == ActivityKind.Server;
        var started = Stopwatch.GetTimestamp();
        while (!Activities.Any(Matches) && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3))
            await Task.Delay(10, cancellationToken);
        return Assert.Single(Activities, Matches);
    }

    public override void OnEnd(Activity activity) => Activities.Add(activity);
}
