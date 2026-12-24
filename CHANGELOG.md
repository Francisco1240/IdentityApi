# Changelog

## v1.0.0

First stable IdentityApi release for integration. The service retains the [MIT license](LICENSE).

### Included

- Email preregistration and activation, password recovery, email changes, MFA and session management.
- Optional OpenIddict authentication, scoped user and role administration, and security audit records. OAuth is off by default. No accounts are seeded.
- PostgreSQL transactional email outbox with shared delivery quotas, bounded retries and recovery of abandoned work. SMTP delivery can remain uncertain.
- Health checks, trusted proxy configuration, local HTTP rate limits and sanitized application telemetry.

### Installation and upgrade

1. For a fresh installation follow [local setup](docs/development.md). Compose supplies PostgreSQL 18 and Mailpit. Configure an independent database password and a persistent Base64 recipient key of at least 32 random bytes. For source builds use .NET SDK 10.0.405.
2. **Breaking change from the template.** The Person and Country APIs are removed. Migration `20261211235118_RemoveSampleDomain` drops both tables and all rows. Export required data and verify a backup before starting Development, which applies migrations automatically. A downgrade cannot recover the rows.
3. For existing installations follow the [database upgrade procedure](docs/deployment.md#database-upgrades). Review legacy registrations individually. Expect renewed user sign-in when crossing the account lifecycle migration. Apply reviewed migrations explicitly in production and deploy matching API and worker versions together.
4. Check liveness and readiness, connect the activation frontend and configure [OAuth clients and credentials](docs/identity.md) if needed.

### Validation and limits

The [local baseline](docs/validation.md#consolidation-release-check) passed 333 tests with no skips, including PostgreSQL migration, concurrency, rollback, recovery and cross-instance activation cases. EF Core reported no pending model changes.

Keep public access restricted pending the [production checks](docs/deployment.md#release-checks). These include independent timing and OpenID assessments, distributed abuse controls, operational key rotation and restore drills, emergency access, audit protection, real SMTP, browser, capacity and telemetry checks.
