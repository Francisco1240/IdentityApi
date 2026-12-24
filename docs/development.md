# Local development

## Toolchain

- .NET / ASP.NET Core runtime 10.0.16; SDK 10.0.405 with patch roll-forward within the selected feature band (`global.json`).
- EF Core tooling 10.0.16, Npgsql EF provider 10.0.4, PostgreSQL 18.
- ASP.NET Core Identity EF stores 10.0.16 (MIT); Core and Stores arrive transitively.
- [MailKit 5.1.0](https://www.nuget.org/packages/MailKit/5.1.0) in WebApi and [MimeKit.Core 5.1.0](https://www.nuget.org/packages/MimeKit.Core) transitively, both MIT and targeting .NET 10. The runtime supplies System.Formats.Asn1.
- [Mailpit v1.35.1](https://github.com/axllent/mailpit/releases/tag/v1.35.1) (MIT) for local development only.
- Mediator.Abstractions and private Mediator.SourceGenerator 3.0.2.
- Serilog 4.4.2, Serilog.AspNetCore 10.0.0, OpenTelemetry 1.21.0.
- xUnit v3 (`xunit.v3.mtp-v2` 4.0.3), Microsoft Testing Platform 2.5.3.
- Testcontainers.PostgreSql 4.17.0 for isolated database tests.

The existing MTP package overrides remain. No VSTest adapter is required. Visual Studio must support the selected .NET SDK and MTP runner.

## Independent local configuration

Copy `.env.example` to `.env` only when no local file already exists. Configure an independent password and a persistent recipient key.

```dotenv
POSTGRES_DB=IdentityApiDb
POSTGRES_USER=identityapi
POSTGRES_PASSWORD=<YOUR_STRONG_LOCAL_PASSWORD>
ConfirmationEmailPolicy__RecipientHashKey=<BASE64_OF_AT_LEAST_32_RANDOM_BYTES>
```

`.env` is ignored by Git and excluded from the Docker build context. Never commit credentials or print resolved Compose configuration. Compose supplies both settings. When running the API directly, provide the key through the environment or the `ConfirmationEmailPolicy:RecipientHashKey` development user secret.

Generate the key once per environment using a cryptographically secure random generator. Store it in a protected secret store, separate from Data Protection and SMTP credentials. All replicas and restarts must use the same value. Startup fails on missing, malformed or short keys. HMAC-SHA256 covers the UTF-8 bytes of the trimmed, Identity-normalized address. Changing the key breaks continuity with previous recipient history. Coordinate rotation before replacing it. Keep both the secret and pseudonymous identifiers out of logs and telemetry.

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
| PostgreSQL volume | `identityapi_postgres_data` |
| Data Protection volume | `identityapi_dataprotection_keys` |
| Mailpit SMTP from the host / Compose | `localhost:1026` / `mailpit:1025` |
| Mailpit web interface | `http://127.0.0.1:8026` |
| Containers | `identityapi-api-1`, `identityapi-db-1`, `identityapi-mailpit-1` |

Keep `name: identityapi`. The `-p` flag and `COMPOSE_PROJECT_NAME` can override it. Do not reuse ApiBase's Compose project, network or volumes. The logical volume `postgres_data` mounts `/var/lib/postgresql`, preserving the PostgreSQL 18 data layout.

Mailpit captures development mail without forwarding it. Its ports bind to loopback and it has no persistent volume. Mailpit periodically prunes messages above 100 or older than one hour. Messages contain sensitive links, so use only test recipients and clear the inbox after testing. API startup and readiness do not depend on Mailpit.

For direct host execution, set `ConfirmationEmailPolicy:RecipientHashKey` in the dedicated `IdentityApi-<GUID>` User Secrets store alongside `ConnectionStrings:Database`. Use the same recipient key as Compose when sharing the database. The connection string format is

```text
Host=127.0.0.1;Port=5433;Database=IdentityApiDb;Username=identityapi;Password=<PASSWORD>
```

Do not copy or alter ApiBase secrets. Direct HTTP uses 8081; the HTTPS profile uses 7199 and 8081. IIS Express uses 46429/44310. Direct execution and Compose cannot simultaneously bind HTTP 8081. The Visual Studio Container profile retains internal HTTP 8080 / HTTPS 8081 with dynamically published ports.

## Database safety

**Development startup automatically invokes Database.Migrate(). Starting the API in Development can apply every pending migration, including RequireUniqueEmail and AddAspNetCoreIdentity (and the destructive RemoveSampleDomain on older databases).** Production does not apply migrations automatically. Schema deployment must be explicit there. Readiness checks connectivity, not migration compatibility.

The local EF tool is pinned in `.config/dotnet-tools.json`. To scaffold or script migrations without using development secrets or startup migration behavior, use Production and a dummy connection in a temporary process environment. Do not run `database update` as part of scaffolding. ApplicationUserConfiguration overrides the email index after Identity configures the base model; assembly configuration scanning remains in place.

Review the [migration and cutover checklist](deployment.md#database-upgrades) before starting against a database with existing data. Generate the SQL for the actual source and target migrations with `dotnet ef migrations script --project Persistence --startup-project WebApi --configuration Release --no-build`. Without migration names this generates the complete script from an empty database.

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

To stop only IdentityApi while preserving its containers and both volumes:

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

The fixture owns one `postgres:18.7` container, a dynamic port, an `identityapi_tests_<GUID>` database and random credentials. It never reads development secrets or accepts an external connection. It applies migrations with MigrateAsync and disposes its resources with Ryuk enabled. Tests run sequentially within the collection. Before each case, the fixture clears attempt history, users, dependent jobs and roles in the disposable database. Each case has its own API factory. The upgrade test restores the latest schema and the outage test resumes its container in `finally` blocks.

Only when Docker operations are authorized:

```sh
dotnet test --solution IdentityApi.sln --configuration Release --no-build
```

CI retains restore, Release build and the full suite on pushes and pull requests. TestServer does not validate real TLS, Kestrel networking or the Compose deployment.

See [validation evidence](validation.md) for test coverage and the limits of local verification.
