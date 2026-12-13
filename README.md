# IdentityApi

[![CI](https://github.com/Francisco1240/IdentityApi/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Francisco1240/IdentityApi/actions/workflows/ci.yml)

IdentityApi derives from ApiBase v1.4.0. The Country/Person sample domain and its HTTP endpoints have been removed. ASP.NET Core Identity and OpenIddict are not implemented yet. This is a development baseline, not a production deployment configuration.

## Architecture

The solution is `IdentityApi.sln`. All seven projects and their dependency directions are retained:

```text
Domain                  -> no project dependencies
Application             -> Domain
Persistence             -> Domain
WebApi                  -> Application, Persistence
Domain.UnitTests        -> Domain
Application.UnitTests   -> Application
WebApi.IntegrationTests -> WebApi
```

Domain retains Result, Error, ErrorType and validation results. Application retains CQRS contracts and Mediator 3.0.2, with scoped mediator registration and internal generated types. There are currently no business commands or handlers. No placeholder handlers or diagnostic controllers have been added to production.

Persistence retains EF Core, Npgsql, ApplicationDbContext and migration history. The current EF model contains no business entities. The sample repositories, IRepository, IUnitOfWork, UnitOfWork and repository scanning have been removed. The unused Scrutor package reference was also removed; no new package was added. Future identity operations should introduce only the contracts they actually need.

WebApi retains controller infrastructure, ApiController error mapping, ProblemDetails, exception handling, Swagger, Serilog, OpenTelemetry and health checks. There are no business HTTP endpoints. Swagger is available in Development, with no sample CRUD operations.

## Toolchain

- .NET / ASP.NET Core runtime 10.0.16; SDK 10.0.405 with patch roll-forward within the selected feature band (`global.json`).
- EF Core tooling 10.0.16, Npgsql EF provider 10.0.4, PostgreSQL 18.
- Mediator.Abstractions and private Mediator.SourceGenerator 3.0.2.
- Serilog 4.4.2, Serilog.AspNetCore 10.0.0, OpenTelemetry 1.21.0.
- xUnit v3 (`xunit.v3.mtp-v2` 4.0.3), Microsoft Testing Platform 2.5.3.
- Testcontainers.PostgreSql 4.17.0 for isolated database tests.

The existing MTP package overrides remain. No VSTest adapter is required. Visual Studio must support the selected .NET SDK and MTP runner.

## Independent local configuration

Copy `.env.example` to `.env` only when no local file already exists, and configure an independent password:

```dotenv
POSTGRES_DB=IdentityApiDb
POSTGRES_USER=identityapi
POSTGRES_PASSWORD=<YOUR_STRONG_LOCAL_PASSWORD>
```

`.env` is ignored by Git and excluded from the Docker build context. Never commit credentials or print resolved Compose configuration. The API does not load `.env` directly; Compose supplies the connection string.

Compose inserts the password into a connection string. Use a long random alphanumeric password for this setup; dotenv quoting does not escape connection-string delimiters. Changing `.env` does not change the password of an already initialized PostgreSQL role.

| Resource | IdentityApi |
| --- | --- |
| Compose project | `identityapi` |
| API from the host | `http://127.0.0.1:8081` |
| PostgreSQL from the host | `127.0.0.1:5433` |
| API internal port | `8080` |
| Database connection inside Compose | `db:5432` |
| Database / local role | `IdentityApiDb` / `identityapi` |
| Network | `identityapi_default` |
| Persistent volume | `identityapi_postgres_data` |
| Containers | `identityapi-api-1`, `identityapi-db-1` |

Keep `name: identityapi`; `-p` and `COMPOSE_PROJECT_NAME` can override it. Do not reuse ApiBase's Compose project, network or volume. The logical volume `postgres_data` mounts `/var/lib/postgresql`, preserving the PostgreSQL 18 data layout. Services remain `api` and `db` without fixed container names.

For direct host execution, configure `ConnectionStrings:Database` in the dedicated `IdentityApi-<GUID>` User Secrets store:

```text
Host=127.0.0.1;Port=5433;Database=IdentityApiDb;Username=identityapi;Password=<PASSWORD>
```

Do not copy or alter ApiBase secrets. Direct HTTP uses 8081; the HTTPS profile uses 7199 and 8081. IIS Express uses 46429/44310. Direct execution and Compose cannot simultaneously bind HTTP 8081. The Visual Studio Container profile retains internal HTTP 8080 / HTTPS 8081 with dynamically published ports.

## Migration transition: review before starting Development

The applied historical migration `20261127051136_InitialCreate` and its designer are preserved unchanged. The new migration `20261211235118_RemoveSampleDomain` removes Person first and Country second. The snapshot now represents an empty business model.

RemoveSampleDomain was validated and applied to the local IdentityApi development database on 2026-12-12, after confirming that both sample tables were empty. Both migrations remain in EF history and both tables are absent. The volume was retained and the IdentityApi containers were stopped afterward. This local validation does not imply that other databases have been migrated. Its Up operation destroys any remaining rows in the two sample tables. Down reconstructs their schema, foreign key and index, but cannot restore deleted data.

Before an authorized future application:

1. Inspect the IdentityApi database for data that needs preservation and back it up if necessary.
2. Review the new migration and its SQL.
3. Validate a fresh database and an upgrade from InitialCreate using the isolated PostgreSQL suite.
4. Apply the reviewed migration only to IdentityApi in a separately authorized operation.

The existing `identityapi_postgres_data` volume remains intact. Do not delete it, rewrite migration history, manually clear `__EFMigrationsHistory`, or use EnsureCreated. A fresh database applies InitialCreate followed by RemoveSampleDomain; an existing database advances from its recorded migration.

**Development startup automatically invokes Database.Migrate(). Starting the API in Development after this change can apply the destructive migration.** Production does not apply migrations automatically. Schema deployment must be explicit there. Readiness checks connectivity, not migration compatibility.

The local EF tool is pinned in `.config/dotnet-tools.json`. To scaffold a future migration without using development secrets or startup migration behavior, use Production and a dummy connection in a temporary process environment. Do not run `database update` as part of scaffolding. The current empty model may produce an EF warning that no IEntityTypeConfiguration implementations were found; no fake entity is required.

## Running Compose after migration approval

The following starts only IdentityApi, but Development startup applies pending migrations as described above:

```sh
docker compose -p identityapi --env-file .env up --build -d
```

Swagger: `http://localhost:8081/swagger/index.html`.

```powershell
Invoke-WebRequest http://localhost:8081/health/live
Invoke-WebRequest http://localhost:8081/health/ready
```

To stop only IdentityApi while preserving its containers and volume:

```sh
docker compose -p identityapi --env-file .env stop
```

No volume reset is required. Do not use `down -v` for this transition.

The API image runs as the official non-root APP_UID. Compose publishes ports only on loopback and waits for PostgreSQL's pg_isready health check. It uses Development and explicitly disables HTTPS redirection for local HTTP. HTTPS redirection remains enabled outside Development. Production reverse proxies require trusted forwarded-header and TLS configuration.

The local PostgreSQL role created by the official image is administrative. Production requires separate least-privilege runtime and migration accounts. GSS encryption is disabled only for the local/test password-authentication connections; this does not configure or disable TLS.

## Tests and CI

```sh
dotnet restore IdentityApi.sln
dotnet build IdentityApi.sln --configuration Release --no-restore
dotnet test --solution IdentityApi.sln --configuration Release --no-build --filter-not-trait "Category=PostgreSql"
```

The Docker-free suite has 22 cases:

| Project / area | Cases | Guarantees |
| --- | --- | --- |
| Domain.UnitTests | 3 | Result contracts, defensive validation copies, Error equality |
| Application.UnitTests | 1 | Real AddApplication registration and scoped ISender resolution without sample handlers |
| HTTP logging | 9 | Safe route templates, payload/query exclusion, generic errors and fallback, 4xx mapping, correlation, host isolation, levels, properties and scopes |
| Health checks | 7 | Liveness independence, readiness and native 503 responses, logging levels and correlation |
| HTTP telemetry | 2 | Incoming context propagation, Serilog correlation, native HTTP/runtime metrics |

The sample-domain tests were removed because their behavior no longer exists. InfrastructureController lives exclusively in WebApi.IntegrationTests and is registered only by the test factories. It exercises the real ApiController and exception middleware without production test endpoints, repositories or fake entities. ApiFactory runs in Production with dummy configuration, no DbContext, a health-check double and OTLP disabled.

Four additional PostgreSQL tests remain under `Category=PostgreSql` (26 total): fresh migration history/table removal, upgrade from InitialCreate, readiness recovery, and an Npgsql child span from a read-only SELECT 1 through a test-only endpoint. All 26 tests passed during local validation on 2026-12-12. The Docker-free command alone does not execute these four tests. After the .NET / EF Core 10.0.16 update, restore, Release build, all 26 tests (including PostgreSQL), and the direct/transitive NuGet vulnerability check passed. Validation used the globally installed SDK 10.0.405; the rebuilt IdentityApi image also passed Swagger and health checks with runtime 10.0.16.

The fixture owns one `postgres:18.7` container, a dynamic port, an `identityapi_tests_<GUID>` database and random credentials. It never reads development secrets or accepts an external connection. It applies migrations with MigrateAsync and disposes its resources with Ryuk enabled. The upgrade test restores the latest schema in finally; no sample-table TRUNCATE remains. The outage test pauses only its own disposable database and resumes it in finally. These tests run sequentially within their collection.

Only when Docker operations are authorized:

```sh
dotnet test --solution IdentityApi.sln --configuration Release --no-build
```

CI retains restore, Release build and the full suite on pushes and pull requests. TestServer does not validate real TLS, Kestrel networking or the Compose deployment. Counts reflect the current infrastructure-only state, not the original 76 sample-domain cases.

## Logging, errors and telemetry

Serilog remains the only log provider. Both bootstrap and host loggers use `Application=IdentityApi`; each host owns its logger without replacing the global static logger. Configuration controls levels and compact JSON console output. Startup failures produce a nonzero exit code.

HTTP completion events record method, route template, status, elapsed time and RequestId. Concrete route values and query strings are excluded; unmatched paths use `[unmatched]`. Successful health probes log at Debug; failures at Error. ILogger scopes and structured properties remain supported. Unexpected exceptions are logged internally and returned as generic 500 ProblemDetails. Expected Results map through ApiController to appropriate HTTP errors.

RequestId is the local HttpContext.TraceIdentifier; TraceId and SpanId come from Activity. The built-in ProblemDetails writer uses Activity.Id for traceId; the JSON fallback uses HttpContext.TraceIdentifier. Internal exception messages are not automatically redacted.

OpenTelemetry subscribes to ASP.NET Core, HttpClient and Npgsql traces and the native HTTP, Kestrel and runtime meters. The default service name is IdentityApi. There are no manual business spans, OTLP log exporters or additional observability containers.

OTLP export is disabled by default. To enable it explicitly:

```text
OpenTelemetry__OtlpEnabled=true
OTEL_SERVICE_NAME=IdentityApi
OTEL_EXPORTER_OTLP_ENDPOINT=https://your-telemetry-endpoint.example:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_TIMEOUT=5000
```

Use a real receiver and external secrets for any OTLP authentication headers. Compose does not automatically forward these settings from the host or .env. An explicit absolute HTTP(S) endpoint is required when enabled; backend reachability is not an API readiness dependency. SDK sampling, batching and timeouts apply.

Safe-route logging is not global redaction: HTTP spans may contain URLs and Npgsql spans may contain SQL and exception details. Do not log credentials, request bodies, authorization headers or personal data. Keep sensitive-data logging disabled and review telemetry retention/access. Tests do not validate an OTLP receiver or outgoing network calls.

## Health and production limitations

`/health/live` checks only process availability. `/health/ready` reuses ApplicationDbContext connectivity and returns native Healthy/Unhealthy text with 200/503. Neither endpoint checks business behavior or pending migrations. Development migrations run before the endpoints become available. No custom retry policy, health publisher, container-level API healthcheck or automatic restart mechanism is configured.

The API has no authentication schemes or policies yet; UseAuthorization alone does not secure endpoints. Production still requires managed secrets, network restrictions, TLS, explicit migrations and appropriate logging access/retention.

## Licenses

IdentityApi retains the original ApiBase MIT license and copyright notice in LICENSE. Dependencies retain their own licenses, including [Mediator MIT](https://github.com/martinothamar/Mediator/blob/v3.0.2/LICENSE), [Serilog Apache 2.0](https://github.com/serilog/serilog/blob/dev/LICENSE) and [OpenTelemetry Apache 2.0](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/LICENSE.TXT). Preserve applicable notices when redistributing.
