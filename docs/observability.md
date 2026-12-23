# Observability

## Deployment and security metrics

Use the existing OpenTelemetry meters. The two date gauges observe the startup snapshot on collection without file, network or database access. Missing series mean unknown or unconfigured. Alert separately if an expected production series disappears. Check each replica and exclude stale samples.

| Instrument | Meaning and recommended starting alerts |
|---|---|
| `identity.security.password_catalog.age` | Seconds since the verified publication date. Use the maximum across replicas. Warn at 60 days, escalate at 80 and page at 90. Investigate negative values or unexplained differences. See the [catalog procedure](deployment.md#password-catalog). |
| `identity.security.certificate.remaining` | Seconds until NotAfter, minimum per configured `slot` across replicas. Slots are Signing, Encryption, Wrapping and their Previous variants. Warn at 30 days, escalate at 7 and investigate nonpositive values immediately. Retain historical decryption material as needed. Excludes TLS terminated elsewhere and generated development credentials. |
| `identity.security.admin.lock.wait` | Histogram in seconds from starting the PostgreSQL administrative advisory lock command until return or failure, including cancellation. |
| `identity.security.admin.lock.held` | Histogram in seconds from successful acquisition through transaction disposal, including rollback. Both histograms measure application elapsed time, including database round trips. Compare merged p95 against the write latency budget. Investigate sustained waits alongside hold times. |
| `identity.security.totp.rejected_reuse` | Counter of rejected reuse. Investigate spikes without attaching account identifiers. |

Alerts are operator configuration. Test delivery and thresholds on the target platform. Sum counter deltas, merge histogram buckets and never sum replicated gauges.

## Delivery metrics and suggested alerts

OpenTelemetry subscribes to the `IdentityApi.Activation` meter. All names below start with `identity.activation.`. Use the OTLP settings in [Logging, errors and telemetry](#logging-errors-and-telemetry) to export them. Labels are fixed categories. Never add addresses, recipient hashes, IDs, tokens, links, SMTP responses or exception text.

| Instrument | Interpretation |
|---|---|
| `scheduling` | Counter by `operation` and `outcome`. `full` counts capacity rejections before account lookup. `suppressed_cooldown` and `suppressed_quota` count resends matching recipient history, regardless of account state. The latest deadline determines the label and quota wins ties. `unchanged` covers other no-ops. |
| `preparation.failures` | One per failed preparation pass before authorization. Fixed `category` values are transient, permanent and timeout. A recovered transient still counts. Shutdown and ineligibility do not. Investigate permanent failures and rising timeouts independently of attempts. |
| `producer.wait` | Successful admission lock acquisition time in seconds. |
| `queue.pending_notices`, `queue.oldest_notice` | Pending security obligations and age of oldest in seconds. Alert on sustained growth or stalled reconciliation. |
| `attempts` | Counter by `outcome` and `reason`. Committed starts use `authorized/none`. Completions use `accepted/none`, `failed` with `connection`, `transient`, `permanent` or `authentication`, or `unknown` with `smtp` or `recovery`. Count starts and completions separately. |
| `retries` | Counter by `outcome` of `scheduled` or `exhausted`. Includes exhaustion after a limit reduction. Expiry and quota deferrals are separate from exhaustion. |
| `jobs`, `processing` | Lifecycle events by `outcome` (including `deferred`, `lost` and `recovered`) and processing duration histogram in seconds. A job can produce several events. |
| `queue.active`, `queue.occupancy` | Gauges of Pending plus Processing jobs and their fraction of MaxActiveJobs. Occupancy can exceed 1 after lowering the limit. |
| `queue.oldest_pending` | Age in seconds since creation of the oldest Pending job, including future retries and quota deferrals. Zero when none are pending. |
| `cleanup.deleted`, `cleanup.duration` | Rows removed per table (`jobs`, `attempts`) and histogram in seconds per periodic run with `outcome=success` or `failed`. Histogram counts include empty runs. A later failure can follow successful batches. Shutdown cancellation is excluded. |

The consumer samples the queue gauges in one aggregate query after a processing cycle, at most once per minute per instance when observed. Sampling has a two-second budget. Export callbacks never access PostgreSQL. Use the maximum of fresh replica samples for a conservative queue estimate. A stalled worker can leave a stale sample. Sum counter increments across replicas and allow for restarts. A crash between commit and measurement can lose events. PostgreSQL remains authoritative for quotas and reconciliation.

### Suggested alerts to tune against normal traffic

- Investigate any SMTP authentication failure, repeated uncertain deliveries or exhausted attempts. Verify relay credentials and provider status before considering an explicit resend.
- Warn at occupancy above 80% for five minutes. Escalate on sustained `full` responses or a rising backlog with no accepted sends. Compare oldest age with retry deadlines and quota windows before diagnosing a stall.
- Investigate missing worker samples, repeated lost leases, two consecutive cleanup failures or no cleanup observations for twice the configured interval. Check database latency and detached attempts that remain unfinished beyond the maximum lease plus a cleanup interval. Recovered attempts contribute to `unknown/recovery` once.
- Watch suppression rates by reason alongside HTTP rate limits. A surge can indicate abuse or overly restrictive quotas. SMTP acceptance does not guarantee inbox delivery, and SMTP offers no exactly-once guarantee.

## Logging, errors and telemetry

Serilog remains the only log provider. Both bootstrap and host loggers use `Application=IdentityApi`; each host owns its logger without replacing the global static logger. Configuration controls levels and compact JSON console output. Startup failures produce a nonzero exit code.

HTTP completion events record method, route template, status, elapsed time and RequestId. Both completion events and GlobalExceptionHandler diagnostics set `RequestPath` to the route template or `[unmatched]`, overriding the raw path inherited from the ASP.NET Core logging scope. Successful health probes log at Debug and failures at Error. ILogger scopes and structured properties remain supported. GlobalExceptionHandler logs the exception type and RequestId without attaching the exception, its message, inner exceptions or stack trace. Clients receive generic 500 ProblemDetails.

Automatic MVC ModelState failures return 400 ProblemDetails with type `Request.Invalid`, a fixed title and detail, and a traceId. These responses omit input values, field names and parser diagnostics. An empty JSON body triggers this response. A request without a body or Content-Type returned 415 on the test controller. Application validation keeps its own error codes, messages and ordered error list.

ApiController.HandleFailure maps Validation to 400, Unauthorized to 401, Forbidden to 403, NotFound to 404 and Conflict to 409. These responses expose the error code and message, so use only client-safe values. Validation results preserve all errors in order.

Failure and any unmapped error type return HTTP 500 with the same generic title and detail as GlobalExceptionHandler and a traceId for correlation. The response omits internal error codes, messages and error collections. The request logs a completion at Error level without raising an exception.

RequestId is the local HttpContext.TraceIdentifier. TraceId and SpanId come from Activity. MVC ProblemDetails, including client errors from HandleFailure, and the built-in ProblemDetails writer use Activity.Id for traceId when available. The exception handler's JSON fallback uses HttpContext.TraceIdentifier.

OpenTelemetry subscribes to ASP.NET Core, HttpClient and Npgsql traces, the native HTTP, Kestrel and runtime meters and both `IdentityApi.Activation` and `IdentityApi.Security`. The default service name is IdentityApi. There are no manual business spans, OTLP log exporters or additional observability containers.

OTLP export is disabled by default. To enable it explicitly:

```text
OpenTelemetry__OtlpEnabled=true
OTEL_SERVICE_NAME=IdentityApi
OTEL_EXPORTER_OTLP_ENDPOINT=https://your-telemetry-endpoint.example:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_TIMEOUT=5000
```

Use a real receiver and external secrets for any OTLP authentication headers. Compose does not automatically forward these settings from the host or .env. An explicit absolute HTTP(S) endpoint is required when enabled; backend reachability is not an API readiness dependency. SDK sampling, batching and timeouts apply.

Serilog sets the native `Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersMiddleware` category to Warning even when the parent category is set to Debug. Its debug messages can include the peer endpoint or a malformed header verbatim. Warnings, errors and the application's structured request completions remain available. Keep separate proxy access logs and framework request logging free of raw headers and URLs.

For every incoming HTTP response, including redirects and errors, `EnrichWithHttpResponse` keeps only the route template, method, status, error type and basic protocol attributes on the server span. Timing and trace correlation remain intact. The allowlist excludes IPs, concrete paths, queries, user agents, header attributes and their legacy equivalents. It also excludes `server.address` even with restrictive `AllowedHosts` because instrumentation can read Host before validation. Review any new span attributes before allowing them. Outgoing HttpClient spans have separate instrumentation and may contain URLs.

The Serilog startup event reports a redacted listening address. Use the configured endpoint for probes and launch tooling. Kestrel metrics aggregate across listener addresses while retaining other dimensions.

IdentityApi disables exemplars for all metrics because a sampled measurement can retain attributes excluded from aggregation. Counters and histograms remain available, but operators lose the direct link from a metric sample to an individual trace. Use trace and span IDs to correlate logs with traces.

Npgsql spans omit `db.query.text`, `server.address` and `db.npgsql.data_source` before export. Exception events receive safe message and stack placeholders at creation. Error status descriptions are sanitized while preserving the exception type, SQLSTATE when available, timing and trace correlation.

EF Core's default `SaveChangesFailed` log includes the exception twice, as an object and as formatted text. ApplicationDbContext replaces only that event with a structured Serilog error containing the underlying exception type and SQLSTATE when available. Optimistic concurrency keeps its separate EF diagnostic. Keep sensitive-data logging disabled. Other EF diagnostics can contain SQL, so parameterize commands and keep credentials and personal data out of SQL literals, tags and logs.

The PostgreSQL regression test forces an activation write to fail and checks rollback, the HTTP response, structured logs and spans in process. Verify the deployed OTLP receiver and its retention and access controls separately.

Delivery metrics work independently of HTTP traces. Local validation inspected OTLP traces and metrics received over HTTP/protobuf from Kestrel behind a temporary reverse proxy. External instrumentation agents, proxy access logs and collector processors can capture or reintroduce addresses, headers and URLs outside IdentityApi's sanitization. Inspect the final data at the destination after deployment and whenever those components change.
