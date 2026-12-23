# Secure deployment and recovery

## Release checks

**Pending release requirement — specialist timing assessment.** Keep registration, resend and activation restricted until a specialist has assessed timing side channels and any findings have been addressed and rechecked. Complete this review before either public exposure or commercialization. Uniform responses and aggregate performance measurements do not establish resistance to account enumeration. SMTP runs asynchronously, but Identity validation, database writes and lock waits can still vary. The local benchmarks measured aggregate performance and cannot establish indistinguishability between account states.

Include password recovery and email changes in the assessment.

1. Use Production, review outstanding migrations and follow the [coordinated cutover](#database-upgrades). Protect database, SMTP and HMAC secrets. Share an encrypted, backed-up Data Protection key ring only within the environment.
2. Verify [trusted reverse proxies](#trusted-reverse-proxies), TLS termination, allowed hosts and restricted backend access. Check that untrusted headers cannot change the client quota or scheme. Confirm the external HTTPS URL does not redirect repeatedly.
3. With synthetic accounts, register through one replica and activate through another. Check that replay fails and suppressed resends create no extra delivery. Verify empty 204 responses with `Cache-Control: no-store` and no recipient-specific retry hints. Check local 429 responses and health endpoints separately.
4. Inspect final logs, traces and metrics after ingress and collector processing. Verify that request and credential data stay private and that correlation, HTTP status and delivery diagnostics remain usable. Repeat after changing the proxy, agent or collector.

Before public release, exercise coordinated restore and certificate rollover in the target environment. Establish break-glass and operator-assisted MFA recovery, independent audit retention and tamper protection, distributed abuse controls, operational secret rotation and least-privilege access. Validate TOTP replay tolerance, concurrent lockout behavior, cookie theft response, browser integrations, protocol conformance, load targets and end-to-end proxy and telemetry redaction. Production catalog quality and the specialist timing-channel review remain pending.

## Trusted reverse proxies

Forwarding is disabled by default. Leave it disabled for direct Kestrel connections. For a single TLS-terminating proxy, replace the example address with the immediate peer Kestrel sees and set the public host for the deployment.

```json
{
  "AllowedHosts": "identity.example.com",
  "ForwardedHeaders": {
    "Enabled": true,
    "ForwardLimit": 1,
    "KnownProxies": ["192.0.2.10"],
    "KnownIPNetworks": []
  }
}
```

The equivalent environment settings include `ForwardedHeaders__Enabled=true` and `ForwardedHeaders__KnownProxies__0=192.0.2.10`. Leave `ASPNETCORE_FORWARDEDHEADERS_ENABLED` unset. Startup rejects that automatic mode because it can clear the framework's proxy restrictions. Restart all replicas after changing trust settings.

- Prefer individual IPv4 or IPv6 addresses. Specify IPv4 in dotted decimal even for dual-mode sockets. For changing proxy addresses use `KnownIPNetworks` with dedicated CIDRs such as `2001:db8:1::/64`. Never trust a shared application subnet. Enabling forwarding requires at least one trusted address or network. Loopback has no implicit trust. Invalid addresses, wildcard peers, /0 networks and nonpositive hop limits fail startup.
- Restrict backend access to the intended proxies. At the public edge strip incoming forwarding headers and set `X-Forwarded-For` and `X-Forwarded-Proto` from the actual connection. Preserve the validated public Host and original HTTPS scheme. Only these two forwarding headers are enabled. The native middleware runs before request logging, HTTPS redirection and rate limiting. A missing or unknown peer cannot supply the client IP or scheme.
- Set `ForwardLimit` to the number of trusted hops represented in the headers. ASP.NET Core processes entries from right to left and stops at an untrusted hop. For two proxies that append entries, trust both and set the limit to 2. Check the actual chains before deployment.
- Replace the default `AllowedHosts` wildcard in production with semicolon-separated host names without schemes or ports. Configure health probes to use an allowed Host and the correct scheme. Host filtering is independent of proxy trust. Verify that external HTTPS requests avoid redirect loops, distinct clients have separate quotas and health checks remain accessible during throttling.

## Production controls

1. Set `ASPNETCORE_ENVIRONMENT=Production` explicitly. Provide exact semicolon-separated `AllowedHosts`, a trusted proxy boundary, TLS, synchronized clocks and private network access to PostgreSQL. Development and Testing settings are unsuitable for public traffic. Only Development runs startup migrations. CI audits transitive NuGet packages and rejects high and critical advisories. Check current SDK, runtime and container advisories separately.

2. Supply secrets through a restricted deployment secret store. Keep PFX passwords, private keys, SMTP, database and client credentials outside build layers and logs. Retain the correct `ConfirmationEmailPolicy__RecipientHashKey` version with backups. Replacing it breaks quota continuity and credential-version comparisons. Require a coordinated transition preserving active windows before changing it.

3. Review the upgrade through `20261222090000_GuardSecurityAudit`. Apply once with a separate migration owner, using a trusted schema and search path. Remove schema creation, ownership, DDL, trigger management, DELETE and TRUNCATE privileges on audit history from runtime identities. Allow SELECT, INSERT and only the notification transfer columns for UPDATE. The trigger rejects historical updates and deletes and permits clearing an obligation only with its matching Outbox job. Archive a filtered projection independently with immutable retention and access controls. Never export protected destinations, token contents or secrets. Database owners retain privileged control.

## Password catalog

Mount a reviewed, read-only UTF-8 password catalog at `PasswordCatalog__Path`. Each line contains 64 hex characters representing SHA-256 of the exact UTF-8 password. Pin SHA-256 of the entire file in `PasswordCatalog__Sha256` and its ISO 8601 UTC publication date in `PasswordCatalog__PublishedAtUtc`. Deliver the pin and date independently via trusted deployment configuration. Verify the publisher signature, license, provenance, at least 3,000 frequent policy-compatible values, service-specific guesses and breached entries offline. A digest in a different algorithm cannot be converted directly. No corpus or plaintext passwords ship here.

Startup enforces at least 3,000 distinct entries in Production, age up to 90 days and file size up to 128 MiB. These bounds cannot establish coverage. Budget memory for the in-memory index. Monitor age, publish a verified replacement before expiry and restart replicas together. Outside Production a missing path disables screening. Login does not retroactively reject existing passwords. Native password storage is unchanged.

1. Record the publisher, source release, actual UTC publication date, permitted use, signature verification, selection criteria and artifact checksum in the restricted release record. Reject unverifiable data. Never refresh the date simply because a file was copied.
2. Build and check the artifact offline. Validate encoding, distinct entries and representative permitted and blocked inputs using synthetic probes. Compute the file digest after final encoding and line endings. Have a second operator verify the pin and provenance.
3. Stage a versioned read-only file and its matching trusted metadata. Validate startup in isolation. Drain and restart the replicas with one consistent version. Check readiness, policy behavior and [age on each replica](observability.md#deployment-and-security-metrics). Keep the previous verified version for rollback only while it remains valid.
4. Review updates at least monthly. Alert at 60, 80 and 90 days. A running process continues using its in-memory snapshot past day 90. A new Production process rejects an older catalog. There is no remote lookup, hot reload or automatic replacement.

## Database upgrades

1. Stop admission and drain existing workers before changing the schema. Stop all old direct-send instances. Back up PostgreSQL, the key ring, certificates with private keys, HMAC secret and trusted configuration together.
2. Review the migration history and outstanding SQL. Rehearse the upgrade on a disposable copy. Apply once with migration credentials before starting matching producers and consumers. Keep direct SMTP delivery disabled.
3. Deploy the same binary and settings everywhere. Keep ingress closed during migration and provisioning. Set the trusted issuer on workers as well. Provision clients with only the required scopes and verify readiness, authentication, recovery and delivery on each replica. With OAuth disabled, account forms, personal APIs and administrative routes are unavailable. Do not run an old worker against the new queue. Before reopening, perform a controlled registration and activation, then verify delivery metrics. Readiness alone does not exercise SMTP.
4. For rollback, pause admission and drain workers first. Preserve the outbox, attempts and secrets. Reconcile uncertain sends before switching versions. Avoid destructive down migrations or blind replay of outstanding messages.

### Upgrade considerations

- `RemoveSampleDomain` drops Person and Country with their data. A downgrade cannot recover deleted rows. Resolve duplicate normalized email addresses before `RequireUniqueEmail`.
- `20261217223924_PendingRegistrationExpiry` adds a nullable UTC expiry and a partial index. It leaves all existing accounts unchanged. A null expiry excludes a user from activation, renewal, activation mail and preregistration cleanup. Retire old confirmation endpoints and update the frontend, `Email__ConfirmationUrl` and rate limit settings together. Do not run mixed versions during cutover.
- For existing unconfirmed accounts, review their origin before deployment. The previous schema has no reliable marker for public preregistrations. Back up the database and separately authorize [the targeted conversion](../Persistence/Scripts/ConvertLegacyRegistration.sql) only for verified legacy preregistrations. It clears their old password hash, rotates both stamps and sets a new expiry. Supply the configured lifetime. Check that exactly one row was updated for each reviewed ID and request a fresh link. Leave confirmed accounts and unrelated accounts untouched. Review any potentially compromised historical credentials before enabling sign-in. Rolling back the schema cannot restore discarded passwords.
- The outbox requires job, reservation and attempt migrations. `OpenIddictAndSecurityAudit` adds the protocol and audit tables. When upgrading through `20261221150845_AccountLifecycle`, existing jobs and attempts default to activation. Existing user grants and valid user tokens are revoked because earlier cookies lack durable sessions. Expect interactive sign-in again. Machine credentials are preserved. Allow for the lifetime of JWTs already issued to independent validators.

## Rotation and emergency access

- Use an existing absolute shared directory at `DataProtection__KeysPath`, plus `DataProtection__Certificate__Path` and `DataProtection__Certificate__Password` for a dedicated RSA PFX. Only on the first isolated start of a new environment set `DataProtection__InitializeEmptyRing=true` on one node. Verify durable key creation and remove that permission before scaling. Never use it during recovery. Production checks for an empty ring, unwrapped key files and unreadable non-revoked keys. These checks cannot detect every missing historical key. Inventory key IDs separately.
- Set `DataProtection__PreviousCertificate__Path` and its password during rotation. Existing files are not automatically rewrapped. Retain the previous private key until all dependent material and backups have a tested migration path. Plan rewrapping before a second rotation. Migrate legacy plaintext rings offline under change control before enabling this profile. Never discard them to satisfy startup. See [Microsoft Data Protection](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/overview?view=aspnetcore-10.0).
- Use distinct RSA keys of at least 2048 bits. For OAuth the replacement must expire later than its still-valid predecessor. Close issuance, stage both sets on all replicas, refresh JWKS at every consumer and verify old refresh tokens and new signatures before reopening. Retain the old set through the last dependent lifetime plus skew and cache propagation. Remove it before certificate expiry. Treat compromise separately by revoking affected credentials. See [OpenIddict key selection](https://documentation.openiddict.com/configuration/encryption-and-signing-credentials).

- TOTP consumption shares the locked user transaction and encrypted `AspNetUserTokens` state across replicas. A successful operation prevents reuse for three minutes across forms, including after enrolment. Rollbacks discard the reservation. Maintain UTC synchronization and alert well before ten seconds of database skew. A valid OTP with excessive skew fails operationally. The separate `OAuth__Limits__MfaRecovery` budget defaults to five POSTs per IP per replica per 15 minutes.
- Maintain two independently secured root accounts with offline recovery codes and distinct custodians. Require two-person approval, restricted access, external incident records, immediate alerts and post-use rotation. Rehearse normal MFA login and restoration regularly. Bootstrap cannot replace an existing root. Password plus one unused recovery code permits limited factor replacement. Total loss of factors and codes has no self-service or operator override. Keep access denied until an independent, previously established proofing process exists.

### Clock and expiry checks

Registration and activation use the application UTC clock. Identity validates token lifetime separately. PostgreSQL timestamps govern reservations, attempt windows and scheduled work. The activation regression test varies the application clock around the stored expiry with a fresh token. Eligibility requires a time strictly before expiry. At the deadline and one microsecond later the account must remain unchanged. This check concerns eligibility at validation time, not the eventual commit time.

Synchronize every application and database host to reliable UTC sources. Monitor offset and time jumps, including after failover. Compare PostgreSQL `clock_timestamp()` with UTC readings bracketing the query and check the host clocks independently. The local checks sampled HTTP dates and database time on one machine. They do not establish a safe drift tolerance across machines. A slow clock can extend eligibility and a fast clock can reject valid links early.

## Coordinated restore

Set `Maintenance=true` on every replica and drain any old processes before restoration. Only liveness returns 200. Readiness and business routes return 503. Provisioning, automatic migrations, automatic Data Protection key generation, delivery and cleanup remain off. Production startup still requires the catalog, certificate and readable key ring. Keep ingress closed. Use encrypted backups and WAL. Run [ReviewRestoredSecurity.sql](../Persistence/Scripts/ReviewRestoredSecurity.sql) with read-only access in isolation. Compare its aggregate inventory and individual records against trusted evidence outside the backup. Counts alone cannot establish correctness.

1. Stop admission and all replicas, including consumers. Isolate the failed primary to prevent concurrent writes. Record the recovery point and any gap in delivery or identity history. Preserve available evidence of SMTP acceptance without collecting message bodies or credentials.
2. Restore a consistent PostgreSQL backup into an isolated target. Check migration history, user and credential state, active jobs, locks, retry deadlines and attempt history before starting the API. Apply only reviewed migrations appropriate for the deployed binary.
3. Restore the environment's protected Data Protection ring, retained keys and access to their encryption material. Preserve revocations. Verify `IdentityApi` as the application name, the activation purpose, the original `ConfirmationEmailPolicy:RecipientHashKey` secret version, shared policies and the trusted activation URL. Verify secret references without printing their values.
4. Reconcile changes after the snapshot before enabling workers. An older restore can revive consumed links, undo password or account changes, lose quota history or make already submitted mail appear pending. Resolve these discrepancies against trusted records. Keep affected accounts and jobs isolated if reconciliation is incomplete. Do not clear reservations or blindly replay SMTP. Restored authorizations with no result follow the existing uncertain-delivery recovery rules.
5. Verify UTC synchronization. Rehearse readiness, queue recovery and cross-replica activation on an isolated test copy with synthetic recipients and controlled SMTP. Workers start with the host unless maintenance is enabled. Never direct live pending jobs to a test sink, since acceptance would mark them sent. Once the recovered target is reconciled and its real SMTP configuration verified, start one replica with ingress restricted. Check readiness and delivery outcomes before bringing up the other replicas and reopening admission. Monitor failed jobs, queue age, quotas and unknown outcomes.

Reconcile root membership, suspension, credential changes, consumed recovery codes and OTPs, pending address changes, revocations, lost quotas and delivery outcomes. Contain affected accounts, invalidate stale sessions and grants, and quarantine uncertain jobs until reviewed. Never infer acceptance from a missing SMTP result. If evidence is missing, keep the affected service offline. Disable maintenance on one isolated replica only after approval, then validate recovery before admitting traffic.

This exercise used a coordinated stop and a consistent snapshot. Production still needs tested encrypted backups, key recovery and propagation, failover and point-in-time recovery drills, and measured recovery time and data loss objectives. SMTP acceptance cannot be rolled back with PostgreSQL. The specialist timing assessment and production catalog qualification remain pending.

## Health and release limitations

`/health/live` checks only process availability. `/health/ready` reuses ApplicationDbContext connectivity and returns native Healthy/Unhealthy text with 200/503. Neither endpoint checks business behavior or pending migrations. Development migrations run before the endpoints become available. No custom retry policy, health publisher, container-level API healthcheck or automatic restart mechanism is configured.

**Email delivery.** Mailpit is for development only. Before deployment, verify the sending domain and test the chosen provider's TLS certificate chain, SMTPUTF8 support, delivery and bounce handling. SMTP acceptance alone cannot guarantee inbox delivery. A timeout after submitting a message can leave delivery uncertain. Retrying blindly can send duplicates.

Registration and resend persist work without waiting for SMTP. Recipient and shared budgets count durable SMTP authorizations. Monitor queue saturation, cleanup failures and unresolved attempts.

**Activation links.** The frontend is still pending. Use HTTPS and keep fragments and request bodies out of analytics, proxy logs and traces. Include invalid links and missing accounts in the specialist review.
