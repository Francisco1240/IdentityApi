# IdentityApi

[![CI](https://github.com/Francisco1240/IdentityApi/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Francisco1240/IdentityApi/actions/workflows/ci.yml)

IdentityApi is an ASP.NET Core Identity service backed by PostgreSQL. It handles passwordless preregistration, email activation, credential recovery, MFA, sessions and global roles. OpenIddict and protected administration are opt-in. IdentityApi derives from ApiBase v1.4.0.

**Before public exposure or commercialization**, complete the [release checks](docs/deployment.md#release-checks), including an independent assessment of timing channels. Uniform HTTP responses do not establish timing resistance.

## v1.0.0

First stable baseline for integration. See the [release notes](CHANGELOG.md#v100) and [private reporting procedure](SECURITY.md). The .NET SDK derives product versions from `VersionPrefix` in [Directory.Build.props](Directory.Build.props). The release tag convention is `vMAJOR.MINOR.PATCH`.

**Upgrading from the sample application?** Back up and export any required data before startup. [RemoveSampleDomain](Persistence/Migrations/20261211235118_RemoveSampleDomain.cs) deletes the Person and Country tables and their contents. Review the [upgrade checklist](docs/deployment.md#database-upgrades) first.

## Start locally

Use Docker Compose for the local PostgreSQL 18, Mailpit and API stack. For a host build, install .NET SDK 10.0.405 as specified by [global.json](global.json). Keep the database password and persistent recipient key out of source control.

1. Follow [local development](docs/development.md) for the SDK, secrets, PostgreSQL and Mailpit. Development startup applies pending migrations automatically. Review the target database before starting.
2. Check `/health/live` and `/health/ready`. Swagger UI and its JSON document are served only in Development.
3. Register through `POST /api/users/register`. The transaction schedules delivery. Use the activation link to set the password through `POST /api/users/activate`.
4. To enable authentication, configure HTTPS, keys, issuer and clients following [OAuth setup](docs/identity.md). With OAuth disabled the personal, administrative and protocol endpoints are unavailable.

## Documentation

| Responsibility | Guide |
|---|---|
| Environment, Compose and CI | [Development and testing](docs/development.md) |
| Public endpoints and resource protection | [Registration and activation](docs/registration.md) |
| OAuth clients, scopes, account forms and administrative API | [Identity and access](docs/identity.md) |
| Outbox, quotas, retries and SMTP | [Transactional email](docs/email.md) |
| Logging, privacy, OTLP, instruments and alerts | [Observability](docs/observability.md) |
| Proxies, catalog updates, migrations, rotation and recovery | [Deployment](docs/deployment.md) |
| Regression coverage and previous local exercises | [Validation evidence](docs/validation.md) · [Outbox and session measurements](docs/validation.md#consolidation-measurements) |

## Architecture

The solution is `IdentityApi.sln`. Project references point toward the inner layers.

```text
Domain                  -> no project dependencies
Application             -> Domain
Persistence             -> Application, Domain
WebApi                  -> Application, Persistence
Domain.UnitTests        -> Domain
Application.UnitTests   -> Application
WebApi.IntegrationTests -> WebApi
```

Domain owns results and errors. Application defines use cases, DTOs and service contracts. Persistence implements Identity, OpenIddict stores, transaction boundaries and the outbox. WebApi owns HTTP, OAuth protocol handling, Razor forms, SMTP transport and background workers. There are no seeded accounts.

Find administrative requests under [Users, Roles and Memberships](Application/Administration). [Identity](Persistence/Identity) groups registration, administration, credentials, MFA and sessions. [Email](Persistence/Email) separates scheduling, processing, jobs and attempts. WebApi keeps [OpenAPI descriptions](WebApi/OpenApi) and [rate limits](WebApi/RateLimiting) alongside the HTTP host.

[Integration tests](WebApi.IntegrationTests) group cases by feature, with database-backed suites under [PostgreSql](WebApi.IntegrationTests/PostgreSql). Public types, mapped entities and test cases retain their v1.0.0 namespaces even where folder names differ.

Deploy matching producers and consumers together. Preserve PostgreSQL, Data Protection keys, certificates and shared secrets as a coordinated recovery set. SMTP acceptance cannot establish exactly-once delivery.

## Licenses

IdentityApi retains the original ApiBase MIT license and copyright notice in LICENSE. Dependencies retain their own licenses, including [Mediator MIT](https://github.com/martinothamar/Mediator/blob/v3.0.2/LICENSE), [Serilog Apache 2.0](https://github.com/serilog/serilog/blob/main/LICENSE) and [OpenTelemetry Apache 2.0](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/LICENSE.TXT). Preserve applicable notices when redistributing.
