# IdentityApi

[![CI](https://github.com/Francisco1240/IdentityApi/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Francisco1240/IdentityApi/actions/workflows/ci.yml)

IdentityApi is derived from ApiBase v1.4.0 and uses Clean Architecture, CQRS, and explicit domain validation. Country and Person remain as complete CRUD examples. ASP.NET Core Identity and OpenIddict are planned but are not implemented yet.

The repository is https://github.com/Francisco1240/IdentityApi and the solution is `IdentityApi.sln`. All seven project names, namespaces, architecture, dependencies, and existing migrations are retained. Local Compose resources, database credentials, User Secrets, logging, and telemetry use an independent IdentityApi identity.

This repository is a development baseline, not a production deployment configuration.

## Technologies and architecture

- .NET 10 LTS and ASP.NET Core Web API
- CQRS with Mediator 3.0.2 (Martin Othamar)
- Entity Framework Core 10.0.15, Npgsql EF Core provider and driver 10.0.4, and PostgreSQL 18
- Repository and Unit of Work patterns
- Result Pattern for expected failures and domain validation
- ASP.NET Core exception handling and ProblemDetails for unexpected request failures
- Serilog 4.4.2 and Serilog.AspNetCore 10.0.0 with structured JSON console logs
- Swagger/OpenAPI and xUnit v3 (`xunit.v3.mtp-v2` 4.0.3) with Microsoft Testing Platform (MTP) 2.5.3

Project dependencies:

```text
Domain                 -> no project dependencies
Application            -> Domain
Persistence            -> Domain
WebApi                 -> Application, Persistence
Domain.UnitTests       -> Domain
Application.UnitTests  -> Application
WebApi.IntegrationTests -> WebApi
```

Application uses repository contracts rather than EF Core directly. WebApi composes the application and persistence services. Controllers send commands and queries through Mediator; handlers coordinate domain operations, repositories, and Unit of Work.

Mediator.Abstractions and Mediator.SourceGenerator are pinned to 3.0.2 in Application. The generator is a private build dependency and generates internal types in the same assembly as the internal handlers. AddApplication configures Scoped lifetimes for the mediator and handlers to match persistence services. Handler methods return ValueTask while repository and Unit of Work contracts retain Task. Consume each ValueTask once.

## Solution structure

```text
IdentityApi.sln
Domain/                 Entities, domain errors, repository contracts, Result types
Application/            Commands, queries, handlers, and response DTOs
Persistence/            DbContext, EF configurations, repositories, and migrations
WebApi/                 Controllers, request contracts, exception handling, Dockerfile
Domain.UnitTests/       Country and Person creation/update tests
Application.UnitTests/  Delete handler and Mediator composition tests using test doubles
WebApi.IntegrationTests/ In-memory HTTP tests and isolated PostgreSQL integration tests
.github/workflows/      Restore, build, and test automation
docker-compose.yml      Local API and PostgreSQL services
.env.example            Environment variable template without credentials
```

## Requirements

- Docker Engine with Docker Compose v2, or Docker Desktop using Linux containers
- Available local ports 8081 (API) and 5433 (PostgreSQL)
- .NET SDK 10.0.404 or a newer patch in the 10.0.4xx feature band, as specified in global.json
- Visual Studio 2026 with support for that SDK feature band, or an editor with the .NET CLI

The solution targets .NET 10 LTS. global.json permits SDK patch updates within the selected feature band and excludes preview versions. Docker uses pinned SDK and ASP.NET runtime images; review and update these versions together when servicing the application. See the [official .NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy).

## Configure local secrets

Copy the example file from the repository root:

```powershell
Copy-Item .env.example .env
```

On Linux or macOS:

```sh
cp .env.example .env
```

Edit the new local file:

```dotenv
POSTGRES_DB=IdentityApiDb
POSTGRES_USER=identityapi
POSTGRES_PASSWORD='<YOUR_STRONG_LOCAL_PASSWORD>'
```

Replace the password placeholder with a new strong local password. Preserve dotenv quoting.

Dotenv quoting and connection-string escaping are separate concerns. Compose inserts the password directly into the connection string; quoting it in `.env` does not escape connection-string delimiters such as semicolons or quotes. For this local configuration, use a long, randomly generated password containing letters and digits. If using passwords with connection-string delimiters in another deployment, construct the connection string with `NpgsqlConnectionStringBuilder` or apply Npgsql's connection-string quoting rules, and store it securely. Never change the actual password by adding connection-string escape characters to `POSTGRES_PASSWORD`.

Compose constructs the API connection string as `Host=db;Port=5432;Database=...;Username=...;Password=...;GSS Encryption Mode=Disable` and supplies it through `ConnectionStrings__Database`. Inside Compose, `db` is the PostgreSQL service hostname. The local database user is created by the official image during first initialization; changing `.env` later does not change an already initialized database user's password.

Local Compose uses password authentication and does not configure Kerberos. `GSS Encryption Mode=Disable` prevents Npgsql 10's default GSSAPI probe from emitting the native `libgssapi_krb5.so.2` warning in the minimal .NET runtime image, without installing unused Kerberos libraries. This option applies only to the local Compose connection; it does not disable TLS or certificate validation, nor does it enable TLS. Production deployments must configure TLS separately and reconsider this option if they require GSSAPI. See [Npgsql security and encryption](https://www.npgsql.org/doc/security.html).

The official PostgreSQL image creates `POSTGRES_USER` as an administrative superuser during initialization. This is convenient for disposable local development but is not an appropriate production API identity. Use a dedicated runtime account with only the required data permissions in production, and a separate account for reviewed schema migrations.

Never commit `.env`, credentials, private keys, or real connection strings. `.env.example` is intentionally available to Git. Avoid sharing resolved Compose configuration or container environment output because it can contain secrets.

For running WebApi directly on the host, configure `ConnectionStrings:Database` with User Secrets using `Host=127.0.0.1;Port=5433;Database=IdentityApiDb;Username=identityapi;Password=<PASSWORD>`. The application does not load `.env` by itself. WebApi has a dedicated `IdentityApi-<GUID>` UserSecretsId. Configure new credentials in that store; do not copy or modify the ApiBase secret store. Create an independent local password for IdentityApi. Changing the ID does not migrate existing secrets.

## Run with Docker Compose

From the repository root:

```sh
docker compose up --build -d
docker compose ps
docker compose logs api
```

The API waits for PostgreSQL's `pg_isready` healthcheck. Compose starts the API in Development, where EF Core migrations run automatically before the API begins serving requests. With a fresh volume, the PostgreSQL 18 image initializes `IdentityApiDb` and the API applies its PostgreSQL `InitialCreate` migration.

Open [Swagger UI](http://localhost:8081/swagger/index.html). Swagger is enabled only in Development.

Published API and PostgreSQL ports bind to `127.0.0.1` only: `8081:8080` for the API and `5433:5432` for PostgreSQL. Container-to-container traffic continues to use `db:5432`, while host tools use `127.0.0.1:5433`. The API runs as the non-root user provided by the official .NET image (`APP_UID`). PostgreSQL 18 stores data in `PGDATA=/var/lib/postgresql/18/docker`; the named volume mounts `/var/lib/postgresql`, as required by the official image's versioned data layout.

Compose uses `ASPNETCORE_HTTP_PORTS=8080` and explicitly sets `Development__DisableHttpsRedirection=true` for its HTTP-only local environment. HTTPS redirection remains enabled by default and cannot be disabled through this option outside Development. Direct HTTP execution uses port 8081; the HTTPS profile uses 7199 and 8081. IIS Express uses HTTP 46429 and HTTPS 44310. Direct execution and Compose are alternative ways to run IdentityApi because both publish HTTP on 8081. The Visual Studio Container profile retains internal HTTP 8080 / HTTPS 8081 with dynamically published host ports; use Compose for the stable local HTTP URL. A production reverse proxy such as Nginx must terminate TLS and forward the original scheme through trusted forwarded headers; configure this for your deployment before exposing the API.

Stop and remove the containers while retaining database data:

```sh
docker compose down
```

## API endpoints

| Method | Route | Successful response |
| --- | --- | --- |
| POST | `/api/countries` | 201 Created, CountryResponse and Location header |
| GET | `/api/countries/{id}` | 200 OK, CountryResponse |
| PUT | `/api/countries/{id}` | 200 OK, updated CountryResponse |
| DELETE | `/api/countries/{id}` | 204 No Content |
| POST | `/api/persons` | 201 Created, PersonResponse and Location header |
| GET | `/api/persons/{id}` | 200 OK, PersonResponse |
| PUT | `/api/persons/{id}` | 200 OK, updated PersonResponse |
| DELETE | `/api/persons/{id}` | 204 No Content |

Country POST and PUT body:

```json
{
  "name": "Chile"
}
```

Person POST and PUT body:

```json
{
  "name": "Francisco",
  "lastName": "Bustos",
  "countryId": "11111111-1111-1111-1111-111111111111"
}
```

Replace the example countryId with the ID of an existing country. PUT obtains the entity ID from the route and replaces the editable fields. IDs and a person's creation date are preserved.

CountryResponse contains `id` and `name`. PersonResponse contains `id`, `name`, `lastName`, `countryId`, `recordDate`, and `countryName`.

`recordDate` is created and stored as UTC using PostgreSQL `timestamp with time zone`, and is returned with the `Z` suffix. Updates preserve the creation timestamp.

PostgreSQL stores timestamps with microsecond precision, while .NET `DateTime` has 100-nanosecond ticks. The POST response uses the in-memory creation value and can contain fractional precision that is truncated when persisted. A subsequent GET or PUT may therefore differ from POST by less than one microsecond. Compare these values at PostgreSQL's precision; updates preserve the persisted creation timestamp and its UTC interpretation.

Validation failures return 400 with specific error codes. Missing entities or a missing requested country return 404. Deleting a country with associated persons returns 409 when detected by the pre-deletion check. Person deletion does not delete its country. There are no collection/list endpoints.

## Build and test

```sh
dotnet restore IdentityApi.sln
dotnet build IdentityApi.sln
dotnet test --solution IdentityApi.sln --filter-not-trait "Category=PostgreSql"
```

Unit tests run without Docker, PostgreSQL, or local secrets. Domain tests cover creation, normalization, validation, and state preservation during updates. Application tests cover deletion success, missing entities, related-person conflicts, cancellation-token forwarding, and propagation of persistence exceptions.

Composition tests exercise each of the eight handlers independently through ISender, discover Application handlers dynamically to validate scoped registration and resolution, and verify validation results and exception propagation. A coordinated pending-save test verifies cancellation without fixed delays. The original 38 tests remain, with eleven additional composition tests (49 total). These are unit tests, not HTTP or PostgreSQL integration tests. GitHub Actions runs restore, Release build, and tests on pushes and pull requests using the .NET 10 SDK specified in global.json.

All three test projects are executable xUnit v3 projects using `xunit.v3.mtp-v2` version 4.0.3. The package version is separate from the xUnit v3 product name. global.json selects the native Microsoft Testing Platform runner in .NET 10; VSTest adapters and Microsoft.NET.Test.Sdk are not required.

All three projects explicitly reference `Microsoft.Testing.Platform`, `Microsoft.Testing.Platform.MSBuild`, `Microsoft.Testing.Extensions.Telemetry`, and `Microsoft.Testing.Extensions.TrxReport.Abstractions` at 2.5.3. These references replace the legacy 2.5.2 versions otherwise selected by the current xUnit dependency graph, while keeping the MTP 2 runner. They can be removed when an adopted xUnit version requires MTP 2.5.3 or newer, after verifying the resolved versions and tests.

To match the full CI validation locally, Docker must be available (the command includes PostgreSQL tests):

```sh
dotnet restore IdentityApi.sln
dotnet build IdentityApi.sln --configuration Release --no-restore
dotnet test --solution IdentityApi.sln --configuration Release --no-build
```

The suite contains 31 Domain cases, 18 Application cases, 18 in-memory WebApi cases, and 9 real PostgreSQL cases (76 total). All 73 previous tests are retained; the Docker-free subset now contains 67 tests. The in-memory WebApi cases exercise real HTTP routing and middleware with repository and Unit of Work doubles. They use Production to skip startup migrations, supply dummy configuration, and remove the DbContext service; no PostgreSQL or secrets are required. Each host owns a CaptureSink and logger, so concurrent hosts do not share the static Serilog logger. These tests do not validate the database provider or network deployment. Use a current Visual Studio 2026 Test Explorer with MTP support for IDE execution. MTP uses its own filtering and reporting options; do not assume VSTest-specific arguments are interchangeable.

EF Core tooling is pinned to 10.0.15 in `.config/dotnet-tools.json`. Restore the local tool with `dotnet tool restore`. The repository already includes the PostgreSQL `InitialCreate` migration; do not generate it again to run the project. In Development, WebApi applies the existing migrations through `Database.Migrate()` on startup.

After an intentional model change, create a migration with a new descriptive name, for example:

```sh
dotnet ef migrations add DescribeModelChange --project Persistence --startup-project WebApi
```

Review generated migrations before deploying; do not use automatic startup migrations in production.

To connect with DBeaver or pgAdmin, use host `127.0.0.1`, port `5433`, and the database/user/password from your local `.env`. Never share the resolved Compose configuration or credentials.

## PostgreSQL persistence

The named volume `postgres_data` is mounted at `/var/lib/postgresql`, the correct persistent mount point for the official PostgreSQL 18 image. The explicit Compose project name `identityapi` produces the volume `identityapi_postgres_data` and network `identityapi_default`, with generated container names such as `identityapi-api-1` and `identityapi-db-1`. The services remain `api` and `db`; no fixed container_name or globally named volume is used. The API image built by Compose is also scoped to this project. Data survives container recreation and ordinary `docker compose down`.

**Destructive operation:** `docker compose down -v` deletes the Compose-managed volume and its database data. Use it only when intentionally resetting disposable development data. A volume is not a backup.

The Compose file declares `name: identityapi`. An explicit `-p` or `COMPOSE_PROJECT_NAME` overrides it; do not reuse the ApiBase project name. A fresh IdentityApi volume initializes its own database and does not rename, reuse, or delete ApiBase data. Changing the Compose project name can select a different volume. Changing the password in `.env` does not update the password in an already initialized PostgreSQL volume; keep the database role and API configuration synchronized.

## Security and production limitations

- Endpoints are currently unauthenticated. `UseAuthorization()` alone does not protect them. Add authentication and authorization policies before exposing sensitive functionality.
- Compose is for local development, publishes PostgreSQL on `127.0.0.1:5433`, runs Development, and serves the API over HTTP on `127.0.0.1:8081`. Other local processes can still access these ports.
- Use managed secrets, appropriate network restrictions, and trusted TLS certificates in production.
- Automatic migrations run only in Development, but deploying the current Compose file unchanged keeps that environment enabled. Production should apply reviewed migrations through an explicit deployment step. Migration failures prevent startup and are outside the HTTP exception handler.
- Unexpected request exceptions return generic 500 ProblemDetails with a traceId. Internal logs retain full exceptions, which may contain sensitive messages or source paths. Restrict access and retention, and never commit logs. There is no automatic secret redaction.
- PostgreSQL prevents deleting referenced countries. A concurrent person creation between the application check and deletion can still cause a database exception and a 500 response. Concurrency handling requires additional work.
- Review dependency security advisories and image updates before deployment. The API uses the official image's non-root user; this does not replace application authentication or database permissions.

Mediator is distributed under the [MIT license](https://github.com/martinothamar/Mediator/blob/v3.0.2/LICENSE). Preserve its copyright and license notices when redistributing it. IdentityApi retains the MIT license and original ApiBase copyright notice in LICENSE; dependencies retain their respective licenses.

## Structured logging

Both bootstrap and host logs use the structured property `Application=IdentityApi`. Only WebApi references Serilog directly (Serilog 4.4.2 and Serilog.AspNetCore 10.0.0). ILogger<T> remains the application-facing logging API. Serilog reads the Serilog section in appsettings.json, environment-specific settings, and environment variables such as Serilog__MinimumLevel__Default=Warning. Compact JSON console output provides one event per line for Docker stdout collection. No file sink or external service is configured.

A local bootstrap logger captures startup failures before DI is available. The host owns its final logger; both are disposed at shutdown. They are independent, not chained, and do not replace the static Log.Logger, so concurrent WebApplicationFactory hosts remain isolated. HostAbortedException is rethrown for EF Core design-time tooling instead of being logged as an application failure. Startup failures return a nonzero exit code.

Request Logging wraps UseExceptionHandler, Swagger, HTTPS redirection, authorization, and controllers. The native GetMessageTemplateProperties option supplies the route template as RequestPath, for example api/persons/{id:guid}; unmatched paths use [unmatched]. Concrete route values and query strings are not included in that completion event. It records method, status, elapsed milliseconds, and RequestId. Serilog's default levels classify 5xx responses and unhandled exceptions as Error and other completions as Information.

Microsoft.AspNetCore informational diagnostics are suppressed to reduce duplicate request summaries. GlobalExceptionHandler keeps its existing generic HTTP 500 ProblemDetails response and logs the full exception through ILogger<T>. For exceptions it handles, the completion event contains the status without attaching the exception again. This is not global deduplication: EF Core or another component can independently log the same underlying failure.

Correlation identifiers are distinct:

- RequestId is HttpContext.TraceIdentifier for the local request.
- TraceId identifies the distributed Activity trace.
- SpanId identifies the current Activity within that trace.

Compact JSON represents Activity identifiers as @tr and @sp when an Activity exists. No custom correlation header is introduced. The existing ProblemDetails contract is unchanged: the built-in writer uses Activity.Id for traceId, while the JSON fallback uses HttpContext.TraceIdentifier.

Application logs retain their message templates, structured properties, scopes, and exceptions using native Serilog behavior. For example, logger.LogInformation("Person {PersonId} created", personId) retains PersonId without changing a central allowlist. Use constant templates and deliberately selected properties; do not log whole entities, request bodies, authorization headers, credentials, connection strings, or personal data. Review identifiers for privacy before recording them.

There is no custom sanitization or automatic secret redaction. Full exception output can contain messages, inner exceptions, SQL details, and source file paths. The safe-route policy applies to request completion events, not arbitrary framework messages or exceptions. Keep EF Core sensitive-data logging and Npgsql Include Error Detail disabled; lowering log levels or changing provider settings can reveal additional information. Restrict log access, define retention, and review logging configuration before production. Client error responses remain generic even when internal logs contain diagnostic details.

The nine in-memory integration tests cover HTTP completion events, safe routes, generic ProblemDetails and its fallback, exception correlation, expected 4xx responses, filtering, concurrent-host isolation, custom structured properties, and scope lifetime. They use repository doubles and do not validate PostgreSQL diagnostics or Docker. The 49 Domain/Application tests and nine logging integration tests are retained; seven health-check tests bring the Docker-free suite to 65 tests; eight PostgreSQL tests are additional.

Testcontainers is used only by the PostgreSQL tests described below. OpenTelemetry collects traces and metrics as described below. Serilog remains the only logging provider; no OpenTelemetry log exporter or Serilog OTLP sink is registered.

Serilog and Serilog.AspNetCore use the [Apache License 2.0](https://www.apache.org/licenses/LICENSE-2.0); see the [Serilog license](https://github.com/serilog/serilog/blob/dev/LICENSE) and [ASP.NET Core integration license](https://github.com/serilog/serilog-aspnetcore/blob/dev/LICENSE). Preserve applicable license and notice files when redistributing dependencies. IdentityApi retains the original MIT license and copyright notice.

## Health checks

Health checks use ASP.NET Core's native middleware and text responses. WebApi references Microsoft.Extensions.Diagnostics.HealthChecks.EntityFrameworkCore 10.0.15, an official Microsoft package under the [MIT license](https://www.nuget.org/packages/Microsoft.Extensions.Diagnostics.HealthChecks.EntityFrameworkCore/10.0.15). No custom production health-check class, controller, publisher, or UI is required.

| Endpoint | Check | Response |
| --- | --- | --- |
| /health/live | HTTP process availability; no database check | 200 Healthy |
| /health/ready | ApplicationDbContext.Database.CanConnectAsync through AddDbContextCheck | 200 Healthy or 503 Unhealthy |

Readiness reuses the application's Npgsql configuration. It checks connectivity, not schema compatibility, write permissions, or business operations, and does not apply migrations or modify data. Native responses do not expose exception messages or connection details. Unhealthy checks may produce internal framework diagnostics in addition to the HTTP completion event.

Development migrations still run before the HTTP server starts: neither endpoint is available during migration, and migration failure still terminates startup. HTTPS redirection is unchanged. Local Compose explicitly permits HTTP in Development; production probes must use the appropriate HTTPS endpoint or trusted reverse-proxy configuration. Restrict operational endpoints at the deployment/network boundary when appropriate.

With the existing local Compose environment running, probe from the host:

```powershell
Invoke-WebRequest http://localhost:8081/health/live
Invoke-WebRequest http://localhost:8081/health/ready
```

Compose retains pg_isready and service_healthy for PostgreSQL. The API has no container-level healthcheck; Compose reporting its process as running does not guarantee HTTP readiness. These endpoints do not automatically restart containers or remove traffic; that requires deployment-level probe configuration. No curl package or additional probe executable is installed in the API image.

Successful health-check completion events use Debug and are filtered by the default Information level. Unhealthy 503 responses retain Error, request duration, RequestId, TraceId, and SpanId. The policy matches the selected endpoint route; unrelated /health paths retain normal request logging.

The checked-in PostgreSQL configuration does not override Npgsql timeouts. The defaults are connection Timeout=15 seconds, Command Timeout=30 seconds, and Cancellation Timeout=2000 milliseconds. The Compose pg_isready timeout of 5 seconds is a separate container probe setting. No retries or custom timeout mechanism were added; there is no separate health-check deadline or guaranteed end-to-end HTTP latency limit. Configure monitoring time budgets with these provider limits in mind. See [Npgsql connection parameters](https://www.npgsql.org/doc/connection-string-parameters.html).

Seven in-memory tests verify native liveness responses, independence from the database, healthy readiness, unavailable readiness, exception-to-503 behavior without client details, successful-probe logging/filtering, and correlated Error completions. The test fixture replaces only the postgresql health-check factory while retaining the production registration and tags; it never contacts PostgreSQL. Real database outage/recovery and container validation require a separate authorized Docker run.

## PostgreSQL integration tests

WebApi.IntegrationTests references Testcontainers.PostgreSql 4.17.0 ([MIT license](https://www.nuget.org/packages/Testcontainers.PostgreSql/4.17.0)) and uses the explicit postgres:18.7 image. The existing xUnit v3 and MTP versions are unchanged. No Testcontainers xUnit adapter, Respawn, new production dependency, or Compose environment is required.

The PostgreSql collection owns one temporary container with an automatically assigned host port, a unique `identityapi_tests_<GUID>` database name, the `identityapi_tests` user, and a randomly generated password. Test ports remain dynamic and do not reserve the development PostgreSQL port 5433. It does not read .env or User Secrets, use fixed development ports, mount development data, or accept an externally supplied database connection. Only the connection returned by that container is used for migrations and cleanup. The test host is also checked to ensure it resolved exactly that connection before tests can issue requests. Never change these tests to accept a development connection.

The fixture starts PostgreSQL before building its WebApplicationFactory. It applies the existing migrations with MigrateAsync against the owned database, never EnsureCreated. The host uses Production, so Program does not run startup migrations. Configuration is provided early through host settings and an in-memory provider; production repositories, Unit of Work, Mediator, EF Core, and health checks are retained. GSS encryption is disabled only in the test connection because this temporary environment does not configure Kerberos.

HTTPS redirection remains enabled in Production. Test clients use https://localhost with redirects disabled: TestServer handles requests in memory, so no real TLS certificate or network listener is required. This validates the HTTP pipeline but not TLS termination, the WebApi Docker image, or Compose networking. Swagger is not enabled in this Production host; its Development-only behavior is unchanged.

Data-mutating tests reset only Person and Country before each test using the fixture-owned connection, preserving migration history. Tests in this collection run sequentially; they do not rely on execution order. The outage test pauses PostgreSQL and unpauses it in a finally block with an independent recovery deadline, preserving the dynamic port. It polls readiness rather than assuming a fixed sleep and verifies that the API host and connection string remain unchanged. At completion the fixture disposes the host and container. Testcontainers' default Resource Reaper (Ryuk) remains enabled for resource cleanup after interruptions. No reusable resources, named development volumes, or prune commands are used. Downloaded images may remain cached.

The eight new tests cover migrations/tables, eager country loading without tracking and UTC materialization, the physical foreign-key delete restriction, Country CRUD, Person CRUD with country changes and timestamp precision, rejected updates preserving persisted state, HTTP 409 for referenced countries, and readiness recovery without restarting the host. They complement domain and mock-based tests rather than repeating every validation combination. A ninth PostgreSQL test verifies that a real query emits an Npgsql client span within the incoming HTTP trace.

Run the 67 Docker-free tests:

```sh
dotnet test --solution IdentityApi.sln --configuration Release --no-build --filter-not-trait "Category=PostgreSql"
```

Discover the nine PostgreSQL tests without starting Docker:

```sh
dotnet test --project WebApi.IntegrationTests/WebApi.IntegrationTests.csproj --configuration Release --no-build --list-tests --filter-trait "Category=PostgreSql"
```

After starting Docker Desktop with Linux containers (or a compatible Docker Engine), run only the PostgreSQL tests:

```sh
dotnet test --project WebApi.IntegrationTests/WebApi.IntegrationTests.csproj --configuration Release --no-build --filter-trait "Category=PostgreSql"
```

These are native xUnit MTP filters, not VSTest --filter expressions. A full unfiltered solution run includes the container tests and therefore requires Docker. Missing Docker or image-download failures are infrastructure failures, not silently skipped tests. The first execution downloads PostgreSQL and Ryuk. Preserve their license notices when redistributing images or dependencies.

Visual Studio Test Explorer can group/filter by the Category=PostgreSql trait; running those tests requires access to Docker. The existing GitHub Actions ubuntu-latest job already runs the full unfiltered suite, so it will include these tests without adding a PostgreSQL service or editing CI. Container execution and Visual Studio behavior still need validation on the target environment; passing the Docker-free suite alone does not validate the new PostgreSQL tests.

## OpenTelemetry traces and metrics

WebApi references OpenTelemetry.Extensions.Hosting, OpenTelemetry.Instrumentation.AspNetCore, OpenTelemetry.Instrumentation.Http, and OpenTelemetry.Exporter.OpenTelemetryProtocol at version 1.21.0. Registration is centralized in WebApi/Observability/TelemetryConfiguration.cs. There are no telemetry dependencies or manual spans in Domain, Application, or Persistence.

ASP.NET Core requests and outgoing HttpClient calls are instrumented automatically. PostgreSQL tracing subscribes directly to Npgsql's existing ActivitySource named Npgsql; Npgsql.OpenTelemetry and EF Core instrumentation are not needed. Metrics subscribe to the native Microsoft.AspNetCore.Hosting, Microsoft.AspNetCore.Server.Kestrel, and System.Runtime meters. No runtime instrumentation package, metrics endpoint, external service, or additional container is required.

The service name defaults to IdentityApi and can be overridden with OTEL_SERVICE_NAME. The resource includes the application assembly version and deployment.environment.name from the hosting environment. Serilog's TraceId and SpanId come from the same Activity as the HTTP span; RequestId remains ASP.NET Core's local request identifier. Existing ProblemDetails responses and exception logging are unchanged. OpenTelemetry logging is deliberately not registered, and traces/metrics are not printed to the JSON log stream.

OTLP export is disabled by default with OpenTelemetry:OtlpEnabled=false. The API runs normally without an observability backend and does not create OTLP exporters in this mode. To opt in through environment variables, supply:

```text
OpenTelemetry__OtlpEnabled=true
OTEL_SERVICE_NAME=IdentityApi
OTEL_EXPORTER_OTLP_ENDPOINT=https://your-telemetry-endpoint.example:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_TIMEOUT=5000
```

The endpoint is illustrative; this repository does not deploy an OTLP receiver. Set a real absolute HTTP(S) base endpoint before enabling export. Standard exporter defaults apply unless overridden, including grpc as the default protocol; use http/protobuf for an OTLP HTTP receiver. The SDK handles signal-specific request paths. This setup uses separate trace and metric AddOtlpExporter registrations, not UseOtlpExporter for all signals. Use the common OTEL_EXPORTER_OTLP_* variables; signal-specific overrides supported by other registration modes are not part of this configuration. Authentication headers, if required, belong in OTEL_EXPORTER_OTLP_HEADERS supplied through an external secret mechanism, never committed configuration. Compose is unchanged and does not automatically forward these variables from the host or .env to the API container.

An invalid or missing endpoint is rejected when export is explicitly enabled. Backend reachability is not a startup or readiness requirement: exporter failures can lose telemetry, but must not be interpreted as database or API health. SDK batch export and host-owned disposal are retained; there are no custom queues or retry policies. Export and shutdown are bounded by SDK timeouts. Sampling uses the SDK's parent-based default: logs may contain trace identifiers for spans that were not sampled or exported.

Privacy: the safe-route policy in Serilog applies to request completion logs, not all telemetry. HTTP spans can contain URL attributes. Npgsql 10.0.4 includes db.query.text and exception events, which can expose SQL literals, internal database details, and exception messages. Disabling EF Core sensitive-data logging does not remove those span attributes. Do not put secrets in URLs or literal SQL; keep commands parameterized and review destination access/retention before enabling export. No bodies, authorization headers, SQL parameter values, or custom business attributes are explicitly added by this integration. There is no custom redaction layer or guarantee that automatic telemetry contains no sensitive data. Health probes remain instrumented; this minimal setup does not suppress their child database spans.

Two Docker-free tests capture SDK output in memory: one checks HTTP trace propagation and correlation with Serilog, and one collects native HTTP and runtime metrics using an explicit flush instead of sleeps. A PostgreSQL test reuses the existing isolated Testcontainers fixture to check the Npgsql parent/child relationship. Test factories explicitly disable OTLP, and assertions use unique trace IDs because activity listeners can observe concurrent hosts in the same process. These tests do not validate an OTLP receiver, outgoing network calls, or Kestrel-specific metrics (TestServer is used). No simulated server or OTLP receiver is included.

OpenTelemetry uses the [Apache License 2.0](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/LICENSE.TXT). Preserve applicable license and notice files when redistributing dependencies; IdentityApi retains the original MIT license and copyright notice.
