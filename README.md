# IdentityApi

[![CI](https://github.com/Francisco1240/IdentityApi/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Francisco1240/IdentityApi/actions/workflows/ci.yml)

IdentityApi derives from ApiBase v1.4.0. ASP.NET Core Identity manages users, activation, credentials and global roles. Phase 6 adds an opt-in OpenIddict server and protected administration. Phase 7 adds account lifecycle controls and security mail. Keep the default deployment isolated until the production checks below are complete.

**Deployment of phases 4.5.3 and 4.5.4.** Deploy the outbox producer and consumer together after both schema migrations. Stop direct-send instances before starting workers. HTTP requests only schedule work.

## Architecture

The solution is `IdentityApi.sln`. All seven projects are retained; Persistence now references Application to implement its registration contract:

```text
Domain                  -> no project dependencies
Application             -> Domain
Persistence             -> Application, Domain
WebApi                  -> Application, Persistence
Domain.UnitTests        -> Domain
Application.UnitTests   -> Application
WebApi.IntegrationTests -> WebApi
```

Domain retains Result, Error, ErrorType and validation results. Application retains CQRS contracts and Mediator 3.0.2, with scoped mediator registration and internal generated types. RegisterUserCommand and its handler provide the first application use case. No placeholder handlers or diagnostic controllers have been added to production.

Persistence owns ApplicationUser and ApplicationRole, both with Guid identifiers generated on construction. ApplicationDbContext inherits IdentityDbContext<ApplicationUser, ApplicationRole, Guid>, calls the base model configuration first, and retains assembly configuration scanning. AddPersistence registers AddIdentityCore, AddRoles and AddEntityFrameworkStores with the policies described below. Microsoft.AspNetCore.Identity.EntityFrameworkCore 10.0.16 is referenced directly only by Persistence. Domain and Application remain independent of Identity, EF Core and Npgsql types. Persistence implements the Application-owned contract through its new inward project reference.

Passwords must contain 15 to 128 Unicode scalar values (code points, not UTF-16 units or grapheme clusters). A single length and catalog validator replaces the default validator, with no digit, case, symbol or distinct-character requirements. Spaces and Unicode are checked without trimming, normalization or truncation. The catalog can reject whole values, including whitespace-only passwords. Identity retains its native PasswordHasher and hash verification. There are no seeded accounts. Application contracts keep Identity managers, framework results and persistence types out of the inner layers.

**Local password screening.** The Identity validator checks the complete password on activation, change and reset. A trusted catalog is mandatory in Production. Operators supply and refresh the data as described in [Production hardening](#production-hardening). See [NIST SP 800-63B-4](https://pages.nist.gov/800-63-4/sp800-63b.html#passwordver) and [OWASP ASVS 6.2.4 and 6.2.12](https://github.com/OWASP/ASVS/blob/v5.0.0/5.0/en/0x15-V6-Authentication.md).

WebApi retains controller infrastructure, ApiController error mapping, ProblemDetails, exception handling, Swagger, Serilog, OpenTelemetry and health checks. UsersController exposes registration, activation and activation email resend. Swagger is available in Development, with no sample CRUD operations.

RequireUniqueEmail is enabled. Identity validates Email and checks its normalized value; PostgreSQL enforces uniqueness through EmailIndex after the new migration is applied. AllowedUserNameCharacters is empty to disable the default ASCII whitelist, which otherwise rejects valid email characters such as apostrophes and international characters. The native user validator still rejects blank usernames and validates email; this does not enforce UserName = Email or verify mailbox ownership. The RegisterUser use case sets UserName = Email.

## RegisterUser application use case

`RegisterUserCommand` receives only an email address. Application trims the address and enforces the 256 UTF-16 unit limit. Persistence sets UserName and Email to that address and calls `UserManager.CreateAsync(user)` without a password. The pending account has no password hash, roles or session. Only the internal response contains the user ID.

Registration does not modify active accounts or extend live registrations. An expired, managed, passwordless registration can be renewed by registering again. Renewal rotates the security stamp and updates the expiry in one optimistic write. After cleanup a fresh registration gets a new ID. Resend never renews an account.

The adapter maps recognized Identity error codes to fixed Application-owned messages, deduplicates equivalent validation errors, and returns Conflict for existing accounts. Precedence is unknown failure, validation errors, then conflict; ValidationResult never mixes conflict and validation types. An empty or unrecognized failed IdentityResult becomes Registration.Failed (Failure). PostgreSQL unique violations are translated only for EmailIndex and UserNameIndex, and the rejected entity is detached so a later save cannot retry it. Unexpected infrastructure exceptions propagate to the existing global error handler. No generic repository, unit of work, separate mapper interface or additional package is introduced.

Cancellation is checked before registration starts. Identity has no cancellation-token overload for CreateAsync. The admission transaction must commit after SaveChanges. A disconnect after commit leaves both registration and job durable. Neither handler calls SMTP.

### POST /api/users/register

Send only `{"email":"person@example.test"}` as JSON over HTTPS. Unknown members, including the former `password` field, produce a sanitized 400. Email is write-only. Keep request bodies, credentials and links out of diagnostics.

| HTTP | Meaning |
| --- | --- |
| 204 | A new or renewed registration has a durable activation job. Existing accounts receive the same empty response without a new job, user ID or Location header. |
| 400 | Invalid JSON or input. Application validation preserves the ordered error list. |
| 415 | Unsupported content type. |
| 500 | Unexpected failure or `Registration.Failed`. The client receives generic ProblemDetails. |
| 503 | Scheduling unavailable or queue full. Both conditions return the same sanitized ProblemDetails. |

Responses use `Cache-Control: no-store`. The controller maps `Registration.AccountAlreadyExists` to the same 204 as success. Keep access restricted pending the [specialist timing review](#secure-deployment-checks-phase-4564).

## User request limits (Phase 4.5.1)

ASP.NET Core applies two concurrency limits and a sliding window per endpoint and peer IP before MVC. Invalid requests also consume IP permits. There is no waiting queue. The three POST routes share 32 simultaneous requests, with separate caps of 4 registrations and 4 activations. Both health checks bypass these limits.

| POST route | RateLimiting section | PermitLimit | WindowMinutes |
| --- | --- | ---: | ---: |
| `/api/users/register` | Register | 5 | 15 |
| `/api/users/resend-confirmation` | ResendConfirmation | 10 | 15 |
| `/api/users/activate` | ActivateAccount | 30 | 5 |

Set positive integer limits under `RateLimiting` in appsettings.json or override individual settings with environment variables such as `RateLimiting__Register__PermitLimit`. Windows use one segment per minute and accept 1–1440 minutes. `MaxConcurrentRegistrations` and `MaxConcurrentActivations` must not exceed `MaxConcurrentRequests`. Invalid limits prevent startup. Restart to apply changes.

All three routes can return sanitized `application/problem+json` with `Cache-Control: no-store` before their normal responses.

- **413** (`Request.BodyTooLarge`) for bodies over 16 KiB (16,384 bytes), including streamed bodies.
- **429** (`Request.RateLimitExceeded`) when admission fails. IP rejections include `Retry-After` in whole seconds, using the full window if no estimate is available. Concurrency rejections omit the header.

Limits are local to each process and reset on restart. IPv4-mapped IPv6 peers share the IPv4 quota. Missing peer addresses share one partition per route. The limiter reads only `Connection.RemoteIpAddress`. Behind a load balancer, clients may share the balancer's quota until trusted forwarding is configured. Monitor the ASP.NET Core rate limiting meter and tune limits under representative load.

Each replica has its own HTTP windows and concurrency permits. With two replicas, a client reaching both can consume up to two registration allowances in one window. Rolling restarts can replenish permits. If the deployment requires a single HTTP budget, enforce it at a shared ingress and keep the local safeguards. PostgreSQL already enforces recipient cooldowns, delivery quotas, the global SMTP budget and active job capacity across replicas sharing the same database, policy and recipient key.

### Trusted reverse proxies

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

### Phase 4.5 roadmap

1. **4.5.1 — HTTP protection** (implemented). Bound public requests independently of account state.
2. **4.5.2 — Secure activation** (implemented). Verify mailbox ownership before establishing the effective password. Prevent credential replacement through link reuse and define pending-account expiry before enabling sign-in.
3. **4.5.3 — Transactional email scheduling** (producer implemented). Persist the registration and its activation job atomically. Deploy jointly with 4.5.4.
4. **4.5.4 — Background delivery** (implemented). Each instance processes one job at a time using recoverable PostgreSQL reservations.
5. **4.5.5 — Delivery safeguards.** Persistent attempt history, recipient cooldowns, shared SMTP budgets, bounded retries, recovery of uncertain deliveries, global queue capacity, retention and delivery metrics are active.
6. **4.5.6 — Deployment checks.** Local integration, privacy and load checks completed. Specialist timing assessment remains mandatory before public exposure or commercialization.
7. **4.5.7 and 4.6 — Recovery and release verification.** See the [combined validation and recovery procedure](#combined-validation-and-recovery-procedure) for the local evidence and remaining release requirements.

## Account activation (Phase 4.5.2)

Identity uses the native Data Protection provider with purpose `IdentityApi.AccountActivation.v1`. Links expire after 24 hours or at the end of the pending registration, whichever comes first. Multiple links may coexist until activation. The previous confirmation purpose cannot authorize password creation.

`SignIn.RequireConfirmedEmail` is enabled for future sign-in checks. A future sign-in implementation must enforce the policy. Authentication has no HTTP endpoints yet.

### POST /api/users/activate

This replaces `/api/users/confirm-email`. The frontend reads `userId` (UUID) and `code` from the URL fragment, removes it from browser history, collects a new password and submits all three fields (`userId`, `code`, `password`) as write-only JSON over HTTPS. A GET must never activate the account. The canonical unpadded Base64Url code is limited to 4,096 characters.

The first successful activation returns an empty 204 without signing in. Missing accounts, ineligible accounts, malformed, expired, wrong-purpose or consumed links return the same 400 `AccountActivation.InvalidLink`. Password errors (`Registration.PasswordRequired`, `Registration.PasswordTooShort`, `Registration.PasswordTooLong`, `AccountActivation.PasswordCompromised`) are returned only after validating the link. Correct the password and retry with the same link. Malformed JSON returns a sanitized 400. Unsupported media types return 415 and unexpected failures return 500.

`ActivateAccountCommand` delegates to the scoped `IAccountActivationService`. After verifying the token, the adapter sets EmailConfirmed, clears the expiry in memory and calls `AddPasswordAsync`. Identity validates and hashes the unchanged password, rotates the security stamp and persists the entire transition in one EF update guarded by ConcurrencyStamp. Failed writes are detached. A concurrent winner invalidates every outstanding link. Replaying an activation cannot replace the password.

`Registration` settings are validated at startup. `LifetimeDays` defaults to 7 (1–365), `CleanupIntervalHours` to 24 (1–168) and `CleanupBatchSize` to 100 (1–1000). Expiry is checked during activation and delivery even before physical deletion. The worker runs after each interval and deletes expired, unconfirmed, passwordless preregistrations in batches, excluding users with roles, claims, external logins or stored tokens. Failures are retried on the next interval.

WebApi sets the Data Protection application name to `IdentityApi`. Outside Production and Compose, omitting `DataProtection:KeysPath` uses the framework's default key storage. Compose mounts the dedicated keys volume at `/var/identityapi/keys` and sets `DataProtection__KeysPath` to its `ring` subdirectory. On first mount, a new volume inherits the directory prepared in the image for `APP_UID` with mode `0700`. Keep the volume across API replacements. Losing the keys invalidates outstanding tokens.

**Pending before production — Data Protection keys.** The development volume provides persistence and filesystem permissions. Configure explicit encryption at rest and protected backups before deployment. Replicas in the same environment must share a key ring. Isolate key storage across environments and from ApiBase. Never commit keys or log token values.

### Activation links across restarts and key rotation (Phase 4.5.7.1)

All replicas must use the same durable Data Protection key ring, application name `IdentityApi` and activation purpose `IdentityApi.AccountActivation.v1`. Configure `DataProtection:KeysPath` on each host to point to shared, access-controlled storage. A database backup alone cannot recover outstanding links. Preserve the original keys and access to their encryption material. The recipient HMAC secret serves a separate purpose and cannot recover links.

Normal rotation keeps older keys available to validate unexpired links. A resend can issue another valid link without extending the registration. The first successful activation sets the password, confirms the email and rotates the security stamp in one update. All outstanding links for that registration then fail, including links issued under different keys.

The PostgreSQL regression test uses the registration and resend endpoints, the outbox processor and the actual activation endpoint. It creates a successor key via the native key manager and reloads the ring on a new host. Hosts missing the issuing key, using an independent ring or using another application name return the same `400 AccountActivation.InvalidLink` and leave the account pending. This response does not distinguish a deployment mismatch from an invalid link. Check the deployment before requesting a new email.

Local verification also stopped all Kestrel processes after SMTP acceptance, then verified rejection with an isolated ring and activation after restoring the shared ring on two replicas. The check covers a controlled rotation with retained keys. It does not establish automatic key propagation times, recovery of deleted or revoked keys, or behavior during a storage outage. Verify the production key store and backup restoration separately.

## Activation outbox (phases 4.5.3 and 4.5.4)

The scoped EF Identity store and UserRegistrationService share one ApplicationDbContext. On creation, the adapter stages a job with the new user ID before calling `UserManager.CreateAsync`. The store's single transactional SaveChanges inserts the user and dependent job in foreign-key order. Keep the store's automatic save and EF transaction behavior enabled. Rejecting the user detaches the staged job. Renewal uses an explicit transaction for the optimistic stamp/expiry update, cancellation of previous active jobs and insertion of the replacement. Rollback leaves the previous generation intact.

`ConfirmationEmailJobs` stores Id, UserId, RegistrationExpiresAtUtc, CreatedAtUtc, AttemptCount, NextAttemptAtUtc, Status and optional CompletedAtUtc. Processing rows alone have a LockId and LockedUntilUtc. A failed job can carry a FailureCode from a closed list. Activation jobs contain no mailbox or credential data. Phase 7 adds a purpose, optional request reference, credential version digest and protected notice recipient. The existing RegistrationExpiresAtUtc column holds the job deadline. Status values are Pending (0), Processing (1), Sent (2), Failed (3) and Cancelled (4). Only terminal rows have a completion time. A partial unique index permits one active activation row (0 or 1) per user. Other indexes order pending work and user history. User deletion cascades to its jobs.

### Capacity and retention (phase 4.5.5.4)

All producers must run the same admission logic and share the same `ConfirmationEmailPolicy`. Registration, renewal and resend take PostgreSQL transaction lock `pg_advisory_xact_lock(45455, 4)` before looking up an account. A separate READ COMMITTED statement checks whether the number of active jobs has reached `MaxActiveJobs` using the existing partial index. The lock spans the Identity and job writes on the same context. Preregistration cleanup takes this lock per batch to see any resend committed at expiry. Consumers use a separate authorization lock and can drain the queue during saturation.

The default limit is 5,000 Pending and Processing jobs combined, including deferred retries and expired reservations awaiting recovery. At capacity, both producer endpoints return the same 503 with `ConfirmationEmail.SchedulingUnavailable` and `Cache-Control: no-store`, even for duplicates and ineligible recipients. Activation and health checks bypass admission. Lowering the limit stops admission until existing work falls below it.

Each instance runs `ConfirmationEmailCleanupWorker` after every `CleanupInterval` (one hour). Each delete locks up to `CleanupBatchSize` rows (500 by default) with `FOR UPDATE SKIP LOCKED`. Full batches trigger another pass. Locked rows are eligible again at the next pass. Failed runs log a fixed diagnostic and retry on the next tick.

| Setting | Default | Rows eligible for deletion |
|---|---|---|
| `CompletedJobRetentionDays` | 7 days | Sent and Cancelled jobs after completion |
| `FailedJobRetentionDays` | 14 days | Failed jobs, including uncertain delivery |
| `AttemptRetentionHours` | 48 hours | Resolved attempts after completion, independently of user and job deletion |

Attempt retention must exceed both 24 hours and the unknown-delivery cooldown. The cleanup worker resolves abandoned attempts in bounded batches before applying retention. It never deletes unfinished attempts. Retention runs from actual completion, including recovery. Preregistration cleanup skips accounts with Pending or Processing jobs to avoid cascading deletion during delivery. Deleting an eligible expired account can still remove terminal jobs before their retention deadline.

### Attempt history, SMTP authorization and retries

The `AddConfirmationEmailAttempts` migration initializes old and new jobs with zero counted attempts and the creation time as the next attempt time. Existing job states and leases remain intact. Stop old writers before upgrading because inserts must now supply the next attempt time.

`ConfirmationEmailAttempts` retains only the reservation UUID, historical job UUID, purpose, pseudonymous 32-byte recipient key, timestamps and optional outcome. There are no cascading references to accounts or jobs. An unfinished attempt has neither completion time nor outcome. No historical sends are inferred. Rolling back drops the new history.

Set limits in `WebApi/appsettings.json` under `ConfirmationEmailPolicy` or use environment variables prefixed with `ConfirmationEmailPolicy__`. All instances must share the same policy and persistent `RecipientHashKey`. Use a separate Base64 secret containing at least 32 random bytes. Changing this secret breaks continuity with the retained history.

| Keys | Defaults | Enforcement |
|---|---|---|
| `RecipientCooldown`, `UnknownDeliveryCooldown` | 1 min, 5 min | From authorization and from uncertain completion or recovery, respectively |
| `RecipientHourlyLimit`, `RecipientDailyLimit` | 5, 10 | Per recipient in rolling 1-hour and 24-hour windows |
| `GlobalMinuteLimit`, `GlobalHourlyLimit`, `GlobalDailyLimit` | 30, 300, 1,000 | Shared across instances in rolling 1-minute, 1-hour and 24-hour windows |
| `MaxAttemptsPerJob`, `InitialRetryDelay`, `MaxRetryDelay`, `JitterPercentage` | 3, 1 min, 15 min, 20 | Includes the first attempt. Every retry needs fresh authorization. |
| `MaxActiveJobs`, `CleanupInterval`, `CleanupBatchSize` | 5,000, 1 hour, 500 | Admission and periodic retention as described above |

The latest applicable deadline wins. An attempt leaves its window at the exact boundary. Every committed authorization consumes budget, including unfinished attempts and SMTP rejections. Requests, reservations and quota deferrals consume no SMTP budget.

Registration and renewal stage the initial job at the earliest recipient availability. A resend during a cooldown or recipient quota returns the same empty 204 without scheduling another job. There is no recipient-specific Retry-After. The worker rechecks every limit before SMTP, including after lease recovery. When a window is full it releases the job to Pending at NextAttemptAtUtc without charging an attempt. A delay beyond registration expiry cancels the job.

`ConfirmationEmailAttemptLimiter` locks the account and job in that order. A short READ COMMITTED transaction takes `pg_advisory_xact_lock(45455, 2)` before reading the latest history in a separate statement. PostgreSQL supplies the timestamps. The worker verifies the live lease, increments AttemptCount and inserts one attempt keyed by LockId before committing. Only a confirmed commit permits SMTP. Finalization locks the job, records the attempt outcome and updates the job in one transaction. The final write checks LockId and the current database clock. Losing the lease rolls back the attempt update too.

Stop older consumers before starting this version. All replicas require the same policy and HMAC key. Only authorized ConnectionFailed and TransientFailure outcomes can schedule an SMTP retry. `MaxAttemptsPerJob` defaults to three including the initial attempt. Authentication failures, permanent rejections and exhausted jobs are terminal.

Before SMTP authorization, a transient PostgreSQL preparation failure allows one immediate retry within the original 30-second delivery budget. The worker repeats the untracked eligibility read, including the lock ID, lease and registration expiry checks. Preparation consumes no quota, does not increment `AttemptCount` and never schedules a persistent retry. Permanent errors, ineligible accounts, shutdown and budget expiry stop preparation. If preparation fails twice, the job closes and an explicit resend remains possible for eligible accounts. Authorization and SMTP are outside this retry. A lost authorization reply never triggers a second authorization or a send.

`ConfirmationEmailRetryPolicy` doubles `InitialRetryDelay` (one minute) after each retryable failure up to `MaxRetryDelay` (15 minutes). It samples uniformly within ±`JitterPercentage` (20%) of the capped delay, bounded by the recipient cooldown and maximum delay. PostgreSQL persists the resulting deadline in NextAttemptAtUtc. The consumer immediately moves on. Every retry needs a fresh reservation and authorization under all limits. A deadline at or beyond registration expiry cancels the job.

The expiry snapshot identifies the registration generation at PostgreSQL timestamp precision. Activation clears the user's expiry. Renewal atomically cancels active jobs, clears their reservations and stages the replacement. A link already in transit can become obsolete. Activation still checks eligibility and the native Identity token.

### Coordinated cutover

1. Verify shared policy, HMAC secret, Data Protection key ring, application name and SMTP configuration. Pause registration and resend, drain in-flight operations and stop older producers and consumers. Reconcile any legacy sends without attempt history before resuming.
2. Back up the database. Apply only outstanding reviewed migrations in order, ending with `AddConfirmationEmailJobs`, `AddConfirmationEmailJobReservations` and `AddConfirmationEmailAttempts`. Phase 4.5.5.5 requires no schema changes.
3. Deploy matching producers and consumers together. Keep direct SMTP delivery disabled. Check readiness, perform a controlled registration and activation, then verify the authorization, acceptance and queue metrics before reopening traffic. Readiness alone does not test SMTP.
4. For rollback, pause admission and drain workers first. Preserve the outbox, attempts and secrets. Reconcile uncertain sends before switching versions. Avoid destructive down migrations or blind replay of outstanding messages.

## Confirmation email delivery

Each `ConfirmationEmailWorker` runs a sequential loop. Every iteration creates a DI scope. `ConfirmationEmailJobProcessor` claims one due Pending or expired Processing row in a short PostgreSQL transaction using `FOR UPDATE SKIP LOCKED` and `UPDATE ... RETURNING`, ordered by NextAttemptAtUtc, creation time and ID. Each claim assigns a new random LockId and a database-clock deadline. Completion or release requires the same job ID, Processing status and unexpired LockId. A stale worker cannot overwrite another reservation. No database transaction spans SMTP.

For activation, the scoped `IConfirmationEmailDelivery` checks ownership, the persisted address, matching unexpired registration generation, unconfirmed email and absence of a password before generating the native Identity token. It checks eligibility, address and security stamp again before handing the Base64Url code to MailKit. Ineligible work becomes Cancelled. Tokens and links exist only in memory during processing. Replicas must share the protected Data Protection key ring and application name.

Worker settings are validated at startup.

| Setting | Default | Allowed range |
|---|---|---|
| `ConfirmationEmailWorker__PollingInterval` | 5 s | 1–60 s when idle |
| `ConfirmationEmailWorker__ErrorDelay` | 10 s | 1–300 s after a processing exception |
| `ConfirmationEmailWorker__LeaseDuration` | 90 s | 50–600 s |

Each claim and completion has its own 5-second cancellation budget. Lookup, token generation and SMTP share 30 seconds, with the SMTP timeout nested inside. The minimum lease includes a 10-second margin. Cancellation is cooperative. The native token generator is synchronous from the caller's cancellation perspective. Shutdown stops new claims, releases unstarted work to Pending and lets an in-flight transport finish within the remaining budget. Completion uses a fresh token independent of shutdown. The host shutdown budget is 45 seconds.

**Uncertain delivery.** Sent means SMTP accepted the message. A failed QUIT preserves acceptance. A lost final reply closes the job as Failed with DeliveryUnknown. During recovery the worker checks the expired LockId against the attempt history. Without authorization it can resume processing. With authorization it atomically closes the unfinished attempt and job as DeliveryUnknown, even if the crash happened before submission. Neither case of uncertain delivery triggers automatic resubmission. An explicit resend is subject to `UnknownDeliveryCooldown` (five minutes from completion or recovery) and the usual quotas. An earlier message may still arrive, so duplicates remain possible.

### Recovery after renewal or deletion

Renewal cancels the previous job and clears its lease. Account deletion can remove the job entirely. A committed authorization survives both events. A worker that finishes normally can still record its result. If it crashes, the cleanup worker can mark the unfinished attempt `DeliveryUnknown` once ten minutes have elapsed since authorization. This is the shared maximum lease across instances. Processing jobs, including expired leases, remain the responsibility of the delivery worker.

Recovery uses the PostgreSQL clock and `FOR UPDATE SKIP LOCKED` on attempts. Both completion paths only update unfinished rows. The first committed result wins. A late reply cannot overwrite it or add a second outcome metric. Recovery never queues another message, consumes another attempt or moves the original quota windows.

For cancelled or missing jobs the provisional recipient block ends at `StartedAtUtc + MaximumLease + CleanupInterval + UnknownDeliveryCooldown` (10 + 60 + 5 minutes by default). This covers the safety margin and a full sweep interval. Recovery normally replaces it with five minutes from completion, capped at the original deadline. A delayed sweep records its actual completion time without restarting an expired block. A real result clears the provisional restriction. Normal recipient cooldowns, quotas and deadlines already persisted on replacement jobs still apply. Keep the cleanup interval short relative to registration lifetime.

### Delivery metrics and suggested alerts

OpenTelemetry subscribes to the `IdentityApi.Activation` meter. All names below start with `identity.activation.`. Use the OTLP settings in the observability section to export them. Labels are fixed categories. Never add addresses, recipient hashes, IDs, tokens, links, SMTP responses or exception text.

| Instrument | Interpretation |
|---|---|
| `scheduling` | Counter by `operation` and `outcome`. `full` counts capacity rejections before account lookup. `suppressed_cooldown` and `suppressed_quota` count resends matching recipient history, regardless of account state. The latest deadline determines the label and quota wins ties. `unchanged` covers other no-ops. |
| `attempts` | Counter by `outcome` and `reason`. Committed starts use `authorized/none`. Completions use `accepted/none`, `failed` with `connection`, `transient`, `permanent` or `authentication`, or `unknown` with `smtp` or `recovery`. Count starts and completions separately. |
| `retries` | Counter by `outcome` of `scheduled` or `exhausted`. Includes exhaustion after a limit reduction. Expiry and quota deferrals are separate from exhaustion. |
| `jobs`, `processing` | Lifecycle events by `outcome` (including `deferred`, `lost` and `recovered`) and processing duration histogram in seconds. A job can produce several events. |
| `queue.active`, `queue.occupancy` | Gauges of Pending plus Processing jobs and their fraction of MaxActiveJobs. Occupancy can exceed 1 after lowering the limit. |
| `queue.oldest_pending` | Age in seconds since creation of the oldest Pending job, including future retries and quota deferrals. Zero when none are pending. |
| `cleanup.deleted`, `cleanup.duration` | Rows removed per table (`jobs`, `attempts`) and histogram in seconds per periodic run with `outcome=success` or `failed`. Histogram counts include empty runs. A later failure can follow successful batches. Shutdown cancellation is excluded. |

The consumer samples all three gauges in one aggregate query after a processing cycle, at most once per minute per instance when observed. Sampling has a two-second budget. Export callbacks never access PostgreSQL. Use the maximum of fresh replica samples for a conservative queue estimate. A stalled worker can leave a stale sample. Sum counter increments across replicas and allow for restarts. A crash between commit and measurement can lose events. PostgreSQL remains authoritative for quotas and reconciliation.

#### Suggested alerts to tune against normal traffic

- Investigate any SMTP authentication failure, repeated uncertain deliveries or exhausted attempts. Verify relay credentials and provider status before considering an explicit resend.
- Warn at occupancy above 80% for five minutes. Escalate on sustained `full` responses or a rising backlog with no accepted sends. Compare oldest age with retry deadlines and quota windows before diagnosing a stall.
- Investigate missing worker samples, repeated lost leases, two consecutive cleanup failures or no cleanup observations for twice the configured interval. Check database latency and detached attempts that remain unfinished beyond the maximum lease plus a cleanup interval. Recovered attempts contribute to `unknown/recovery` once.
- Watch suppression rates by reason alongside HTTP rate limits. A surge can indicate abuse or overly restrictive quotas. SMTP acceptance does not guarantee inbox delivery, and SMTP offers no exactly-once guarantee.

### POST /api/users/resend-confirmation

Send the required `email` field in a JSON body over HTTPS. OpenAPI marks the address as write-only. Successful admission returns an empty 204 regardless of account state. Transient scheduling unavailability returns 503. Invalid input returns 400 ProblemDetails, unsupported media types return 415 and unexpected server errors return a generic 500. Responses use `Cache-Control: no-store`. Timing differences and abuse controls remain production concerns.

Mediator dispatches the internal `ResendEmailConfirmationCommand`. The handler trims the email, checks the 256 UTF-16 unit limit and uses the framework's `EmailAddressAttribute` for basic syntax validation. Invalid input returns the existing required, length or format validation error before any account lookup. The command hides the address from public properties, JSON and string formatting. Keep the command payload and recipient out of logs, traces and metric labels.

The handler passes the trimmed address to `IConfirmationEmailScheduler`. The scheduler locks the account by its Identity-normalized address, checks recipient history and conditionally inserts a pending job in one transaction. An active-job conflict is a successful no-op. Missing, expired, unmanaged and confirmed accounts do not enqueue work. No request extends registration lifetime. Unexpected failures are surfaced via the sanitized error handler.

## Confirmation email transport

Application defines `IConfirmationEmailSender`. For activation, WebApi provides a scoped MailKit adapter that accepts one recipient, a user ID and an already encoded confirmation code. It creates text and HTML alternatives with the same link. The link uses the configured frontend URL and a fragment containing `userId` and `code`. The sender never derives the URL from request headers. The development URL `http://localhost:5173/activate` is a placeholder for a future frontend.

WebApi validates email, SMTP and worker options at startup without contacting SMTP. Configure the following keys through environment variables or the appropriate secret store. The production defaults deliberately leave the address, URL and SMTP host unset.

| Setting | Policy |
| --- | --- |
| `Email__FromName`, `Email__FromAddress` | A sender name and one mailbox |
| `Email__ConfirmationUrl` | Trusted absolute HTTPS URL without user info, query or fragment. HTTP is limited to development loopback. |
| `Smtp__Host`, `Smtp__Port` | Server hostname or IP and port 1–65535 |
| `Smtp__Security` | Require `StartTls` or `SslOnConnect`. Only Development permits `None` for anonymous loopback or Mailpit. |
| `Smtp__Username`, `Smtp__Password` | Configure both securely for authentication, or omit both for an anonymous relay. Never commit credentials. |
| `Smtp__Timeout` | Total time budget from 1 to 30 seconds, default `00:00:10` |

Explicit SMTP 4xx and 5xx rejections map to TransientFailure and PermanentFailure respectively. Other recognized failures include ConnectionFailed and AuthenticationFailed. The sender logs only bounded categories. Keep SMTP protocol logging and link tracking disabled. International mailboxes require SMTPUTF8 support.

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

## Migration transition: review before starting Development

The historical migrations `20261127051136_InitialCreate` and `20261211235118_RemoveSampleDomain`, including their designers, are preserved unchanged. RemoveSampleDomain removes Person first and Country second.

`20261213052314_AddAspNetCoreIdentity` adds the seven conventional Identity tables: AspNetUsers, AspNetRoles, AspNetUserRoles, AspNetUserClaims, AspNetRoleClaims, AspNetUserLogins and AspNetUserTokens. User/role primary and foreign keys use PostgreSQL uuid. Normalized user and role names have unique indexes; normalized email initially has a non-unique index. Up creates tables and indexes without seed data or changes to existing tables; Down drops the Identity tables and their data. This migration was applied transactionally to the local IdentityApiDb on 2026-12-13 after verifying the two prior history entries. Validation confirmed seven Identity tables, uuid user/role keys, indexes and foreign keys, with Country and Person absent. No development users or roles were created. The API image was rebuilt; Swagger, OpenAPI and both health checks returned HTTP 200. IdentityApi containers were stopped and the existing volume retained; ApiBase was unchanged. Other databases still require an authorized migration.

RemoveSampleDomain was validated and applied to the local IdentityApi development database on 2026-12-12, after confirming that both sample tables were empty. Both migrations remain in EF history and both tables are absent. The volume was retained and the IdentityApi containers were stopped afterward. This local validation does not imply that other databases have been migrated. Its Up operation destroys any remaining rows in the two sample tables. Down reconstructs their schema, foreign key and index, but cannot restore deleted data.

`20261213054939_RequireUniqueEmail` changes only EmailIndex to a unique index on NormalizedEmail; Down restores the non-unique index. Its SQL was reviewed and applied transactionally to IdentityApiDb on 2026-12-13 after confirming the three prior history entries and zero duplicate non-null normalized emails. The unique index was verified, EF reported no pending model changes, and development still contained zero users and roles. The rebuilt API passed Swagger, OpenAPI and both health checks; IdentityApi containers were stopped with their volume preserved and ApiBase unchanged. The transaction will fail on duplicate non-null normalized emails; review and resolve existing duplicates explicitly before application. PostgreSQL still permits multiple NULL values: RequireUniqueEmail enforces a supplied valid email through UserManager, while direct database writes can bypass that application validation. The migration does not alter or delete account data.

`20261217223924_PendingRegistrationExpiry` adds a nullable UTC expiry and a partial index. It leaves all existing accounts unchanged. A null expiry excludes a user from activation, renewal, delivery and cleanup. Retire old confirmation endpoints and update the frontend, `Email__ConfirmationUrl` and rate limit settings together. Do not run mixed versions during cutover.

For existing unconfirmed accounts, review their origin before deployment. The previous schema has no reliable marker for public preregistrations. Back up the database and separately authorize [the targeted conversion](Persistence/Scripts/ConvertLegacyRegistration.sql) only for verified legacy preregistrations. It clears their old password hash, rotates both stamps and sets a new expiry. Supply the configured lifetime. Check that exactly one row was updated for each reviewed ID and request a fresh link. Leave confirmed accounts and unrelated accounts untouched. Review any potentially compromised historical credentials before enabling sign-in. Rolling back the schema cannot restore discarded passwords.

Before an authorized future application:

1. Inspect the IdentityApi database for data that needs preservation and back it up if necessary.
2. Review the new migration and its SQL.
3. Validate a fresh database and upgrades from InitialCreate and RemoveSampleDomain using the isolated PostgreSQL suite.
4. Apply the reviewed migration only to IdentityApi in a separately authorized operation.

The existing `identityapi_postgres_data` volume remains intact. Do not delete it, rewrite migration history, manually clear `__EFMigrationsHistory`, or use EnsureCreated. A fresh database applies InitialCreate, RemoveSampleDomain, AddAspNetCoreIdentity, RequireUniqueEmail, PendingRegistrationExpiry and AddConfirmationEmailJobs in order; an existing database advances from its recorded migration.

**Development startup automatically invokes Database.Migrate(). Starting the API in Development can apply every pending migration, including RequireUniqueEmail and AddAspNetCoreIdentity (and the destructive RemoveSampleDomain on older databases).** Production does not apply migrations automatically. Schema deployment must be explicit there. Readiness checks connectivity, not migration compatibility.

The local EF tool is pinned in `.config/dotnet-tools.json`. To scaffold or script migrations without using development secrets or startup migration behavior, use Production and a dummy connection in a temporary process environment. Do not run `database update` as part of scaffolding. ApplicationUserConfiguration overrides the email index after Identity configures the base model; assembly configuration scanning remains in place.

SQL review command (after building, with the temporary Production environment and dummy connection configured):

```sh
dotnet ef migrations script PendingRegistrationExpiry AddConfirmationEmailJobs --project Persistence --startup-project WebApi --configuration Release --no-build
```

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

## Phase 5 — internal user and global role administration

With OAuth off, only trusted in-process code can invoke these Mediator requests. With OAuth on, the same requests require an authenticated administrative actor. No default grants are created.

- `GetUsersQuery`, `GetUserByIdQuery`, `GetRolesQuery`, `GetRoleByIdQuery` and `GetUsersByRoleQuery` return projected DTOs without hashes, stamps or tokens. Email is personal data. Do not log DTOs or commands.
- Pages start at 1, default to 20 items and accept 1–100. Offset overflow is rejected. Ordering uses normalized email or role name followed by ID. Counts and items are separate reads under READ COMMITTED. Concurrent changes can shift page boundaries. User detail includes all current roles.
- `CreateRoleCommand`, `RenameRoleCommand` and `DeleteRoleCommand` use RoleManager. Names are trimmed, free of control characters and limited to 256 UTF-16 units before and after Identity normalization. The unique normalized index arbitrates concurrent creation. A rename uses Identity optimistic concurrency. Deletion locks the role and refuses to cascade through memberships or claims.
- `AssignRoleCommand` and `RevokeRoleCommand` address users and roles by GUID. Membership changes lock the role before the user, then use UserManager on the same database transaction. Repeating the requested state succeeds without updating the user. Only confirmed users with a password and no registration expiry may receive roles. Removal remains available for inactive users.

Use a clean scoped context for each command. Unrelated pending writes cause a conflict. Failed operations return stable application errors. A lost commit reply can still leave a committed change. Reconcile current state before repeating a write. Registration and email delivery remain separate.

Role names alone confer no administrative authority. All memberships are global, without product or tenant isolation. Never delegate an ordinary role that a downstream application interprets as a platform administrator.

## Phase 6 — OpenIddict and protected administration

### Coordinated deployment

OpenIddict 7.10.1 runs in WebApi with EF Core 10 and PostgreSQL in Persistence. The integration uses the server, ASP.NET Core validation, local server integration and EF stores. The explicit Microsoft.Bcl.Cryptography 10.0.16 reference supersedes vulnerable transitive 10.0.2 (GHSA-jhxf-6qff-p2jg).

1. Back up PostgreSQL, the Data Protection ring, both OAuth certificates with private keys, the recipient HMAC secret and deployment configuration together. Review the upgrade script from `AddConfirmationEmailAttempts` to `OpenIddictAndSecurityAudit`. Apply it once with migration credentials before starting the new replicas. The four OpenIddict tables and `SecurityAuditEvents` share the existing database. Down discards these records.
2. Keep `OAuth__Enabled=false` until TLS, proxy trust, exact AllowedHosts, clock synchronization and the external HTTPS issuer are configured consistently. This switch hides account pages and protocol and administrative controllers. Public registration, activation, resend and health endpoints remain available. Keep ingress closed to untrusted callers during provisioning.
3. Mount a persistent, protected Data Protection ring shared by replicas at `DataProtection__KeysPath`. It protects cookies, activation links, MFA setup and per-user encrypted authenticator seeds. A lost ring can prevent MFA sign-in. Never fall back to an unprotected seed.
4. Supply different RSA signing and encryption PFX files via `OAuth__Signing__Path` and `OAuth__Encryption__Path` with their respective `__Password` secrets. Use managed private key storage or protected files, preferably RSA 3072 or stronger. TLS uses a separate certificate. Development alone may opt into `OAuth__DevelopmentCertificates=true`. Rotate before expiry using `PreviousSigning` and `PreviousEncryption` with the same structure. Ensure every node trusts both sets before switching issuance. Account for OpenIddict certificate selection, JWKS cache duration, token lifetime and clock skew. Retire old credentials only after dependent artifacts are no longer valid.
5. Configure the issuer as an HTTPS origin. Provision first-party clients once from a restricted operator environment. Example environment keys, without secrets:

```text
OAuth__Enabled=true
OAuth__Issuer=https://identity.example.test
OAuth__Clients__portal__Kind=Public
OAuth__Clients__portal__RedirectUri=https://portal.example.test/callback
OAuth__Clients__portal__LogoutUri=https://portal.example.test/signed-out
OAuth__Clients__portal__Refresh=true
OAuth__BrowserOrigins__0=https://portal.example.test
OAuth__Resources__reports.read=reports-api
OAuth__Clients__service__Kind=Service
OAuth__Clients__service__Scopes__0=reports.read
OAuth__Clients__operations__Kind=Admin
OAuth__Clients__operations__RedirectUri=https://ops.example.test/callback
OAuth__Clients__operations__LogoutUri=https://ops.example.test/signed-out
```

Supply `OAuth__Clients__service__Secret` and `OAuth__Clients__operations__Secret` independently through secure configuration. Use at least 32 random bytes encoded as Base64. Keep these values out of source control and browser code. For providers restricting environment variable names, use a configuration file for resource keys containing dots. Run the published application from its content root:

```sh
dotnet WebApi.dll --provision-clients
```

Provisioning uses the native managers and a database transaction. Reapplying identical client settings preserves grants. Changed registrations revoke existing grants and tokens. Drain issuance and restart replicas to invalidate local metadata caches. Omitted clients persist. Retire them explicitly through a controlled operator procedure. The running web process only needs the issuer, certificates, server settings and shared infrastructure configuration. Keep provisioning secrets separate. Client types are Public (PKCE), Web (confidential PKCE), Admin (confidential PKCE with administrative scopes, no refresh) and Service (client credentials). Only approved first-party clients can use this profile. Offline access and explicit consent prompts require interactive approval. Broader third-party onboarding still requires policy and client review.

### Sessions and integrations

- Discovery is at `/.well-known/openid-configuration`. Resolve `jwks_uri` there. Use an OIDC library with exact callback URIs, state, nonce and S256 PKCE. Interactive clients use `/connect/authorize` and `POST /connect/token`. Prefer a BFF for sensitive web clients. Public clients have no secret. BrowserOrigins is an exact HTTPS allowlist for cross-origin protocol calls, without ambient credentials.
- Users sign in at `/account/login`. Activation is mandatory. Antiforgery protects forms. The secure, HttpOnly, SameSite=Lax session cookie lasts up to eight hours. Five failures lock the account for 15 minutes by default. Enroll a TOTP authenticator under `/account/mfa` after password confirmation. Protect the setup screen and never copy its contents to telemetry. Enabling MFA invalidates existing sessions and grants.
- `/connect/userinfo` returns the subject and email only with the relevant scope. No additional profile fields are currently stored. Client credentials require an explicitly provisioned resource scope. Independent APIs must validate signature, issuer, lifetime, token type, audience and scopes. Access tokens are signed readable JWTs. Never use an ID token for API authorization.
- Defaults are two-minute codes, five-minute access and ID tokens and a seven-day absolute refresh lifetime. Refresh requires both client permission and `offline_access`. Exchanges check the user, security stamp and current client permissions. Serialize refresh operations in each client. Reusing a rotated token can invalidate the grant. Use `POST /connect/revocation` for individual revocation.
- `/account/logout` and `/connect/endsession` require confirmation by POST. Session logout revokes authorizations linked to that cookie. Sign out everywhere rotates the security stamp and revokes subject grants and tokens. Local validation checks token and authorization entries. Independent offline validators may accept a previously issued access token until expiry. Require central validation before promising immediate revocation externally.
- See `OAuth` in appsettings.json for lifetimes, lockout and per-minute limits. IP controls run before authentication. Administrative read and write limits also partition on the authenticated subject. Limits are local to each replica. The cleanup worker invokes native token and grant pruning every 12 hours with a 31-day age threshold.

### Administrative access

Activate an account through the normal email flow, verify the operator independently, enroll MFA and approve its immutable GUID. Run `dotnet WebApi.dll --bootstrap-root <verified-guid>` from a restricted console. There is no public bootstrap API or default password. The operation serializes with administrator changes, rejects a different first administrator, creates the two protected roles and writes an audit record. Reauthenticate after provisioning. Establish a second independently secured root for recovery.

| Operation under /api/admin | Scope |
| --- | --- |
| GET users | identity.users.read |
| GET users/{userId}, GET roles/{roleId}/users | identity.users.read and identity.roles.read |
| GET roles, GET roles/{roleId} | identity.roles.read |
| POST roles, PUT or DELETE roles/{roleId} | identity.roles.manage |
| PUT or DELETE users/{userId}/roles/{roleId} | identity.memberships.manage |

Use an Admin client, Bearer token for `identity-api`, MFA and current membership in Identity.Root or Identity.Admin. Writes require authentication within 15 minutes. Role writes take a JSON name. Supply the strong ETag from GET role as If-Match on rename or deletion (428 missing, 412 stale). Successful creation returns 201 and Location, other writes return 204. Existing administrative errors map to sanitized ProblemDetails.

Protected roles have fixed GUIDs. Ordinary role CRUD cannot modify them. Only a different operational root may change protected memberships. Self-changes are forbidden and protected assignments require MFA. Administrative writes serialize under PostgreSQL transaction lock (600, 1), recheck actor authority and commit the mutation, membership revocations and audit together. This favors integrity over high write throughput. The audit stores action, actor, client, targets, time and correlation for committed operations. Restrict read/delete privileges. Request diagnostics cover failures separately.

### Recovery and release gates

Restore the database, key ring, certificates and settings as a consistent set with ingress closed. Reconcile grants and changes made after the backup, especially revocations and lost audit events. Revoke potentially resurrected grants, invalidate affected sessions, verify discovery, JWKS, MFA, role membership and readiness on every replica, then reopen traffic. Never downgrade the schema as a recovery shortcut. A compromised private key requires immediate incident response rather than normal overlap.

Before public release, exercise coordinated restore and certificate rollover in the target environment. Establish break-glass and operator-assisted MFA recovery, independent audit retention and tamper protection, distributed abuse controls, operational secret rotation and least-privilege access. Validate TOTP replay tolerance, concurrent lockout behavior, cookie theft response, browser integrations, protocol conformance, load targets and end-to-end proxy and telemetry redaction. Production catalog quality and the specialist timing-channel review remain pending.

### Phase 6 validation evidence

The Release campaign passed 301 cases with no skips. The new PostgreSQL cases exercise the code and PKCE round trip, client credentials, lockout, MFA enrollment, refresh replay, explicit revocation, all ten administrative routes, version preconditions, root races and rollback on audit failure. Membership contention includes duplicate revocation and assignment against revocation or rename. Separate rename tests cover concurrent edits and deletion after validation.

The subsequent focused review ran the six OAuth tests and the disabled-server test. They check S256-only discovery, rejection of plain PKCE, persisted absolute refresh expiry across rotation, rate limits before client authentication and per actor, and HTTP 404 with OAuth off. Administrative writes now recheck token expiry and MFA freshness after the advisory lock. A regression test advances the clock while the request waits and verifies that the stale write is denied but reading remains possible.

A disposable populated upgrade preserved a pre-existing role. Two local Kestrel processes behind a TLS proxy shared PostgreSQL and signing material. A Node client verified a service access token with the advertised JWKS before and after replacing a replica. Sixteen sequential local client credential requests alternating between replicas had a median of 17 ms and maximum of 337 ms. This is a smoke measurement, not a load target. Synthetic credential, access token, IP, query and user agent markers were absent from captured application logs and OTLP trace and metric exports in that scenario. Interactive tests used HTTP clients with cookies and forms. Real browser, external client and production infrastructure validation remain necessary.

## Phase 7 — Account lifecycle

### Cutover and recovery

1. Stop old producers, consumers and OAuth replicas together. Back up the database, shared Data Protection ring, certificates, HMAC key and configuration. Review and apply `20261221150845_AccountLifecycle` once after the Phase 6 migration. Existing jobs and attempts default to activation. Existing user grants and valid user tokens are revoked because earlier cookies lack durable sessions. Expect interactive sign-in again. Machine credentials are preserved. Allow for the lifetime of JWTs already issued to independent validators.
2. Deploy the same binary and settings everywhere. Keep ingress closed during migration and provisioning. Set the trusted issuer on workers as well. Provision clients with only the required scopes and verify readiness, authentication, recovery and delivery on each replica. With OAuth disabled, account forms, personal APIs and administrative routes are unavailable. Do not run an old worker against the new queue.
3. Restore a consistent backup behind closed ingress with workers stopped. Reconcile suspensions, password and MFA changes, redeemed codes, session revocations, pending approvals, outstanding notifications and uncertain SMTP outcomes against independent records. Invalidate potentially restored credentials and grants before reopening. A database rollback can resurrect used recovery codes. Arrange verified operator recovery when the key ring or all factors have been lost. Never bypass MFA by email, edit encrypted values manually or treat a schema downgrade as a recovery procedure.

### Personal access and administrative controls

Provision personal scopes explicitly, for example `OAuth__Clients__portal__Scopes__0=identity.account.read`. These routes accept interactive bearer credentials for `identity-api`. The subject comes from the token. Service clients cannot request these scopes. Use the configured HTTPS origin or a trusted back end.

| Method and route | Scope | Result |
| --- | --- | --- |
| GET /api/account | identity.account.read | Own ID, email, confirmation, MFA and password flags |
| GET /api/account/sessions?page=1 | identity.sessions.read | Up to 50 sessions ordered by sign-in time and ID |
| DELETE /api/account/sessions/{sessionId} | identity.sessions.manage | 204, scoped to the caller |
| DELETE /api/account/sessions | identity.sessions.manage | 204, including the caller and offline grants |
| PUT or DELETE /api/admin/users/{id}/suspension | identity.users.suspend | Suspend or reactivate |
| POST /api/admin/users/{id}/unlock | identity.users.unlock | Clear temporary lockout and failure count |
| DELETE /api/admin/users/{id}/sessions | identity.users.sessions.revoke | Invalidate all credentials for existing sessions |

Every interactive login records a `UserSessions` row. Cookie validity requires a live row, current stamp and eligible account. The listed expiry is the cookie deadline. A session remains visible and revocable while a valid token and grant remain linked to it. Individual logout revokes that session's grants and tokens. The cleanup worker retains rows for 31 days beyond cookie expiry to cover the maximum offline lifetime. No raw cookies, bearer tokens or IPs are stored in this table.

Administrative actions require the existing MFA and freshness policy, prohibit self-targeting and require a different operational root for privileged targets. Authority is rechecked after acquiring locks. Pending accounts cannot be unlocked into active accounts. Suspension persists until explicit reactivation. Unlocking preserves suspension and reactivation preserves temporary lockout. Reactivation never restores previous sessions. Maintain two independently secured roots because temporary lockout or key loss can still prevent operator access.

### Forms and credentials

Use HTTPS and antiforgery-protected POST forms under `/account`. Sensitive responses use no-store. The signed-in page links to security settings. Password and email changes and MFA management require the current password and the current authenticator code when enabled. The MFA setup proof lasts up to `OAuth__ReauthenticationMinutes` (default and maximum 5). Security changes rotate the stamp, invalidate pending credential work and revoke all sessions, grants and tokens atomically with the audit and notice obligation. Sign in again after changes.

- `change-password` uses the activation password policy. `forgot-password` gives a uniform response even for suppressed or ineligible requests. `reset-password` requires the private email code, new password and TOTP if enabled. Temporary lockout must expire or be cleared first. Neither flow signs users in.
- `change-email` stages a single encrypted destination in `PendingEmailChanges`. A new request supersedes the old one. `confirm-email-change` accepts a code bound to the request, purpose, account, stamp and deadline. Privileged accounts require distinct approvals from both mailboxes in either order. Others receive a notice at the previous address. The old identity remains authoritative until final confirmation. Email and username, including normalized values, change together under existing uniqueness constraints. Both addresses receive completion notices.
- Password recovery and email confirmation codes are generated at delivery with a 30-minute maximum from scheduling. The message directs users to a fixed issuer URL and a separate private code for the POST body. Keep codes out of URLs, logs and support tickets. The activation provider and its lifetime are unchanged.
- Enroll under `mfa`, then sign in and use `mfa/recovery-codes` to generate ten single-use backup codes. Save them offline immediately. Regeneration replaces the set. `mfa/replace` preserves the prior seed until a new TOTP is verified. `mfa/disable` is forbidden for privileged accounts. Replacement and disabling invalidate existing backup codes.
- `mfa/recover` consumes a backup code with the current password. It revokes sessions and issues a separate Secure, HttpOnly, SameSite=Strict recovery cookie for at most ten minutes. This cookie can only finish replacement. Successful completion, global revocation or another stamp change invalidates the proof. An interrupted recovery consumes the code and leaves the old factor in place. Use another backup code or a verified operator process. Data Protection protects seeds, recovery codes, destinations and temporary proofs.

### Shared mail and operational limits

The existing worker and attempt ledger cover all purposes. Recovery uses a domain-separated HMAC of the credential version. Approval jobs also reference the request. Tokens, links and message bodies are never stored in the Outbox. Activation and reset each permit one active job per account. Security notices carry a protected snapshot of the intended mailbox so later address changes cannot redirect them.

- `OAuth__Limits__Recovery` defaults to five forgot-password submissions per IP per 15 minutes per replica. Under `ConfirmationEmailPolicy`, `RecoveryCooldown` defaults to five minutes, `RecoveryHourlyLimit` to 3, `RecoveryDailyLimit` to 5 and `EmailChangeHourlyLimit` to 3 requests per account. Recovery attempts also consume the existing shared recipient and global budgets. Retain request audit rows throughout the quota window.
- Defensive operations remain available when the queue is full. The audit event stores a pending obligation with an encrypted recipient. The worker transfers it to a seven-day job and clears the pending fields in one transaction. A pending notice for an existing account reserves the last slot ahead of ordinary admission. If a restore or manual deletion leaves an obligation without its account, the worker skips it and retains it for operator reconciliation. Investigate before any manual delivery. Watch the count and oldest age of `SecurityAuditEvents` with non-null `PendingNotification`, failed transfers and terminal delivery failures. Exclude pending rows from archival. Queue capacity limits active jobs only. A prolonged outage can accumulate obligations.
- Account locks serialize lifecycle changes with grant and token issuance. OpenIddict response events commit before the protocol reply. A lost reply can still leave a committed change. Reconcile state before retrying. SMTP already authorized can finish after cancellation. Obsolete codes are rejected and uncertain deliveries retain the existing no-automatic-retry policy. No guarantee of inbox delivery or exactly-once SMTP.

### Validation scope and remaining gates

After acquiring account locks, session writes, administrative writes and token exchanges check the persisted token, expiration and associated authorization. Revocation of an individual token during a lock wait prevents the waiting operation. An incorrect authenticator code allows another verification attempt without displaying the setup secret again.

The final Release campaign passed all 319 cases (302 existing and 17 new) in one run with no skips. The build reported zero warnings or errors. EF Core found no pending model changes. The NuGet vulnerability check covered direct and transitive packages in all seven projects and reported no known vulnerabilities at review time.

The local suite exercises protected HTTP forms, independent devices, offline revocation, MFA replacement and recovery, competing resets, dual approvals, suspension versus refresh, notification saturation, audit rollback, log and trace markers, controlled SMTP and an upgrade from populated Phase 6 data in a temporary schema. Repeat browser, proxy, exported telemetry, failover and coordinated restore checks on the deployment platform. Verify operator recovery, audit retention, backlog alerting, distributed abuse controls, TOTP replay tolerance and compromised-password screening. Extend the pending specialist timing assessment to recovery and email changes before public exposure or commercialization. Uniform HTTP responses do not prove timing resistance.

## Tests and CI

```sh
dotnet restore IdentityApi.sln
dotnet build IdentityApi.sln --configuration Release --no-restore
dotnet test --solution IdentityApi.sln --configuration Release --no-build --filter-not-trait "Category=PostgreSql"
```

The suite has 202 Docker-free cases and 100 PostgreSQL cases. Selected areas are listed below.

| Project / area | Cases | Guarantees |
| --- | --- | --- |
| Domain.UnitTests | 3 | Result contracts, defensive validation copies, Error equality |
| Trusted forwarding | 24 | Startup validation, explicit trust, header spoofing, IPv4 and IPv6, hop limits, HTTPS, rate limiting and health checks |
| User request limits | 13 | IP and endpoint isolation, concurrency, health independence, body limits, startup validation and rejection privacy |
| Application.UnitTests | 8 | Scoped dispatch, validation, registration result preservation after commit and command privacy |
| ResendEmailConfirmation handler | 6 | Validation, normalization of surrounding whitespace, scheduling errors, cancellation and command privacy |
| HTTP logging | 14 | Safe route templates, listener and proxy diagnostics, sanitized binding errors, payload/query exclusion, generic errors and fallback, correlation, host isolation, levels, properties and scopes |
| HTTP registration | 4 | Uniform 204, validation order, sanitized failures, cache policy, credential privacy and OpenAPI |
| HTTP activation | 3 | Single-use 204, uniform invalid-link errors, cache policy, credential privacy and OpenAPI |
| HTTP confirmation email resend | 4 | 204 and 503, validation errors, request cancellation, cache policy, address privacy and OpenAPI |
| HTTP error mapping | 9 | Five client error mappings, multiple validation errors, sanitized server failures, trace correlation and log checks |
| Health checks | 7 | Liveness independence, readiness and native 503 responses, logging levels and correlation |
| HTTP and database telemetry | 8 | Incoming context propagation, Serilog correlation, proxy and legacy attribute privacy across HTTP statuses, Npgsql error privacy, native HTTP/runtime metrics |
| Identity composition/model | 3 | Scoped managers/stores/context, Guid keys, unique email index, job schema and uniqueness and snapshot consistency without a database connection |
| Identity policies | 8 | ASCII/Unicode length boundaries, spaces, native hashing, unique-email option and unrestricted username character set |
| Activation tokens | 2 | Provider and lifetime configuration, tampering and user, purpose and security stamp binding. Activation tests cover expiry and key persistence across hosts. |
| ActivateAccount command and service | 22 | Input validation, safe serialization, Mediator dispatch, expiry, password retry, replay prevention, conflicts and failed write cleanup |
| Confirmation email transport | 14 | Startup validation, loopback SMTP, MIME links, SMTPUTF8, TLS enforcement, rejection privacy, timeout, cancellation and input safety |
| Confirmation email delivery | 3 | Shared lease limit, scoped registration, empty identifiers, cancellation before lookup and sanitized store failure |
| Confirmation email retry policy | 3 | Retryable outcomes, attempt limit, exponential backoff, jitter and delay bounds |
| Registration adapter | 15 | Full queue rejection before Identity, safe error translation, multiple errors and precedence, joint job staging, failed insert cleanup, unrelated exception propagation, response shape and cancellation |

The sample-domain tests were removed because their behavior no longer exists. InfrastructureController lives exclusively in WebApi.IntegrationTests and is registered only by the test factories. It exercises the real ApiController and exception middleware without production test endpoints, repositories or fake entities. ApiFactory runs in Production with a dummy database connection, a health-check double and OTLP disabled. It retains the DbContext registration so Identity stores can resolve, but these tests never open its connection.

### Historical validation before Phase 4.5.2

The following results describe the previous registration and repeatable confirmation contracts. They do not validate the new activation flow.

**Historical baseline before Phase 4.5.1.** All 152 tests passed in one Release run, including 123 Docker-free cases and 29 PostgreSQL cases using Testcontainers. No tests failed or were skipped. The 13 SMTP cases use temporary loopback listeners and send no external mail.

After correcting Serilog isolation in the SMTP test host, all 123 Docker-free cases passed again. The 13 SMTP tests and the concurrent host isolation test also passed five consecutive rounds. The local sinks received events and the hosts preserved the process-wide logger throughout creation and disposal.

Separate Kestrel, PostgreSQL and Mailpit checks used the link delivered after registration to confirm the account. The first POST persisted `EmailConfirmed`. Repeating it returned 204 without changing PostgreSQL `xmin` or `ConcurrencyStamp`. Invalid, expired and wrong-user codes and unknown accounts produced identical 400 responses except for `traceId`. All eight registration and confirmation responses included `Cache-Control: no-store`. No sensitive values were found in the captured responses, logs or traces.

The HTTP tests wait briefly for OpenTelemetry to publish the completed server span, then require exactly one match for the request trace ID. All three tests using this check passed five consecutive runs.

Separate HTTP checks with Kestrel, PostgreSQL and Mailpit verified that registration created one unconfirmed account and delivered one valid confirmation link. A case-insensitive duplicate returned the same empty 204 without another message. When SMTP was unavailable, the account remained persisted and the response was still 204. Empty, 14-character and 129-character passwords produced identical 400 responses before and after account creation, except for `traceId`. All nine registration responses included `Cache-Control: no-store`.

Separate HTTP checks with Kestrel, PostgreSQL and Mailpit verified that resend delivered one message to the stored address of a pending account without changing its security stamp. The original link confirmed the account and the new link remained valid. Missing and confirmed accounts generated no messages. All valid requests returned an empty 204, including when SMTP refused the connection or either timeout elapsed. Client cancellation closed the SMTP connection without setting the delivery failure flag. No sensitive values were detected in the captured responses, local logs or traces.

A separate check with PostgreSQL and Mailpit confirmed that cancellation immediately after persistence still allowed one email to arrive. The code from that message confirmed the account in a fresh scope. Invalid and duplicate registrations generated no additional messages. With SMTP unavailable or either timeout exhausted, registration still succeeded and the account remained unconfirmed. The active trace recorded `registration.confirmation_delivery_failed=true` and retained its original status.

Separate checks used the built API image and an isolated Mailpit instance with synthetic recipients. They verified SMTPUTF8, matching HTML and plain-text links, native Identity token validation, and safe failure when SMTP was unavailable. Authenticated STARTTLS succeeded with a trusted test certificate and a local revocation list. An unknown issuer and a hostname mismatch both prevented delivery. Captured local logs and traces showed no tokens, recipient addresses or credentials.

Separate Compose validation confirmed that the API ran as UID 1654 with mode `0700` on the key directory and `0600` on the key file. After the API container was recreated with the same volume, the native provider accepted a previously issued token and rejected it after the security stamp changed.

### Current PostgreSQL test coverage

The isolated PostgreSQL tests cover migrations, cleanup, readiness, telemetry, Identity and uniqueness. Registration and activation cases check rejection of the old payload, passwordless creation, duplicate handling, expiry and renewal, password validation, single-use links and concurrent activations with different passwords. Run them against disposable databases before deployment. Outbox tests inject job insert failures on creation and renewal, check rollback and sanitized logs, race concurrent resends, retain terminal history and verify deletion by cascade.

PostgreSQL transport tests invoke delivery explicitly with a recording sender. They verify stored recipients, token validity, skipped deliveries, safe sender failures and cancellation independently of scheduling.

The concurrency test verifies that exactly one account persists and the other command returns a conflict. The losing context detaches the rejected user, keeps an unrelated role tracked and successfully saves a change to that role. The registration tests also check captured Serilog events for the supplied passwords and stored password hashes.

The fixture owns one `postgres:18.7` container, a dynamic port, an `identityapi_tests_<GUID>` database and random credentials. It never reads development secrets or accepts an external connection. It applies migrations with MigrateAsync and disposes its resources with Ryuk enabled. Tests run sequentially within the collection. Before each case, the fixture clears attempt history, users, dependent jobs and roles in the disposable database. Each case has its own API factory. The upgrade test restores the latest schema and the outage test resumes its container in `finally` blocks.

Only when Docker operations are authorized:

```sh
dotnet test --solution IdentityApi.sln --configuration Release --no-build
```

CI retains restore, Release build and the full suite on pushes and pull requests. TestServer does not validate real TLS, Kestrel networking or the Compose deployment. Counts reflect the infrastructure and Identity foundation, not the original 76 sample-domain cases.

### PostgreSQL recovery and ambiguous commits (Phase 4.5.7.2)

Tests interrupted registration with its outbox job, renewal with job replacement, activation, SMTP authorization and delivery completion. A deferred trigger terminated the session before commit. In separate cases a local relay withheld the successful reply until PostgreSQL reported an idle session, then disconnected the client. Independent database reads verified rollback in the first case and the complete change in the second. No partial writes, orphaned registrations or duplicate jobs were observed.

A connection error alone cannot tell the caller whether PostgreSQL committed. Reconcile persisted state before considering a retry. The tests do not establish that replaying an ambiguous transaction is safe.

Rolled-back authorization consumed no quota. When authorization committed but its reply was lost, one attempt counted against quota and the worker did not start SMTP. After lease expiry, recovery marked that attempt `DeliveryUnknown` without resending. The same recovery applied when a prolonged database outage prevented recording acceptance by the test sender. A committed acceptance remained `Sent` despite a lost reply. These checks do not guarantee exactly-once SMTP delivery.

## Logging, errors and telemetry

Serilog remains the only log provider. Both bootstrap and host loggers use `Application=IdentityApi`; each host owns its logger without replacing the global static logger. Configuration controls levels and compact JSON console output. Startup failures produce a nonzero exit code.

HTTP completion events record method, route template, status, elapsed time and RequestId. Both completion events and GlobalExceptionHandler diagnostics set `RequestPath` to the route template or `[unmatched]`, overriding the raw path inherited from the ASP.NET Core logging scope. Successful health probes log at Debug and failures at Error. ILogger scopes and structured properties remain supported. GlobalExceptionHandler logs the exception type and RequestId without attaching the exception, its message, inner exceptions or stack trace. Clients receive generic 500 ProblemDetails.

Automatic MVC ModelState failures return 400 ProblemDetails with type `Request.Invalid`, a fixed title and detail, and a traceId. These responses omit input values, field names and parser diagnostics. An empty JSON body triggers this response. A request without a body or Content-Type returned 415 on the test controller. Application validation keeps its own error codes, messages and ordered error list.

ApiController.HandleFailure maps Validation to 400, Unauthorized to 401, Forbidden to 403, NotFound to 404 and Conflict to 409. These responses expose the error code and message, so use only client-safe values. Validation results preserve all errors in order.

Failure and any unmapped error type return HTTP 500 with the same generic title and detail as GlobalExceptionHandler and a traceId for correlation. The response omits internal error codes, messages and error collections. The request logs a completion at Error level without raising an exception.

RequestId is the local HttpContext.TraceIdentifier. TraceId and SpanId come from Activity. MVC ProblemDetails, including client errors from HandleFailure, and the built-in ProblemDetails writer use Activity.Id for traceId when available. The exception handler's JSON fallback uses HttpContext.TraceIdentifier.

OpenTelemetry subscribes to ASP.NET Core, HttpClient and Npgsql traces, the native HTTP, Kestrel and runtime meters and `IdentityApi.Activation`. The default service name is IdentityApi. There are no manual business spans, OTLP log exporters or additional observability containers.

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

## Secure deployment checks (Phase 4.5.6.4)

**Pending release requirement — specialist timing assessment.** Keep registration, resend and activation restricted until a specialist has assessed timing side channels and any findings have been addressed and rechecked. Complete this review before either public exposure or commercialization. Uniform responses and aggregate performance measurements do not establish resistance to account enumeration. SMTP runs asynchronously, but Identity validation, database writes and lock waits can still vary. The local benchmarks measured aggregate performance and cannot establish indistinguishability between account states.

1. Use Production, review outstanding migrations and follow the [coordinated cutover](#coordinated-cutover). Protect database, SMTP and HMAC secrets. Share an encrypted, backed-up Data Protection key ring only within the environment.
2. Verify [trusted reverse proxies](#trusted-reverse-proxies), TLS termination, allowed hosts and restricted backend access. Check that untrusted headers cannot change the client quota or scheme. Confirm the external HTTPS URL does not redirect repeatedly.
3. With synthetic accounts, register through one replica and activate through another. Check that replay fails and suppressed resends create no extra delivery. Verify empty 204 responses with `Cache-Control: no-store` and no recipient-specific retry hints. Check local 429 responses and health endpoints separately.
4. Inspect final logs, traces and metrics after ingress and collector processing. Verify that request and credential data stay private and that correlation, HTTP status and delivery diagnostics remain usable. Repeat after changing the proxy, agent or collector.

### Local validation results

The Phase 4.5.6.4 Release build completed without warnings or errors. All 271 tests passed. EF Core reported no pending model changes and `git diff --check` passed.

Two Kestrel replicas behind a temporary reverse proxy shared a disposable PostgreSQL database. The local SMTP server accepted one activation message. The second replica activated the account, and the first rejected link reuse. Duplicate registration and suppressed resends returned empty 204 responses without generating another delivery. Forged forwarding headers failed to bypass the IP limit. Health checks remained available during throttling.

The final check found none of the synthetic sensitive markers in Serilog output or the 38 OTLP batches inspected. The receiver retained HTTP route templates, status codes, delivery metrics and rate limiting metrics. These results apply to the local configuration tested.

### Transaction contention and capacity

The producer lock serializes admission across all replicas. Adding API processes does not remove this bottleneck. Monitor PostgreSQL lock waits alongside request latency, 429/503 rates, queue occupancy and the age of pending work. Preserve atomic admission when investigating slowdowns.

Phase 4.5.6.3 used two local Kestrel processes and PostgreSQL 18.7. In 6,048 measured resend requests against already queued work, the capacity check averaged under 0.5 ms in each run at 4,000, 4,750 and 5,000 active jobs. With eight concurrent requests at 80–95% occupancy, the advisory lock statement averaged about 31–38 ms. At 100%, early 503 responses did less work. Admission resumed when workers released slots. These local figures describe this workload only. The benchmark raised HTTP window limits after testing the defaults separately.

## Combined validation and recovery procedure

Phases 4.5.7.4, 4.5.7.5 and 4.6 combine the earlier concurrency, crash, ambiguous commit and capacity checks with a local recovery exercise. Two Release Kestrel processes ran in Development behind a temporary HTTPS reverse proxy with PostgreSQL 18.7, controlled loopback SMTP and a local OTLP receiver. The exercise used a one-job capacity, shorter delivery intervals and synthetic accounts. These settings were confined to the exercise.

- The proxy handled 39 requests across all three user routes, OpenAPI and both health checks. Checks included empty 204 responses, invalid input and replay, 16 KiB enforcement, unsupported media types, local 429 responses, an injected persistence failure (500) and shared saturation (503). Activation and readiness remained available at capacity.
- After stopping both replicas, a logical dump was restored into a new database. User, job, attempt and migration records matched the snapshot. Both replicas restarted with a copy of the original key ring, the same recipient HMAC key and matching policies. The stored password hash survived. A still-valid link worked once across replicas and an already consumed link stayed invalid. The scheduled retry respected its stored deadline. The uncertain delivery was not automatically resent. Recipient quota and cooldown still suppressed requests.
- The idempotent EF script ran twice on a fresh database and twice on a populated prior schema. All eight migrations were recorded once and the existing reservation survived the upgrade.
- No selected synthetic markers were found in the 83 captured application log lines, 112 OTLP trace batches or 131 metric batches. HTTP route templates, status attributes and delivery and rate limit metrics remained visible. This was a local sample. Review the actual ingress, collector and storage pipeline separately.

### Clock and expiry checks

Registration and activation use the application UTC clock. Identity validates token lifetime separately. PostgreSQL timestamps govern reservations, attempt windows and scheduled work. The activation regression test varies the application clock around the stored expiry with a fresh token. Eligibility requires a time strictly before expiry. At the deadline and one microsecond later the account must remain unchanged. This check concerns eligibility at validation time, not the eventual commit time.

Synchronize every application and database host to reliable UTC sources. Monitor offset and time jumps, including after failover. Compare PostgreSQL `clock_timestamp()` with UTC readings bracketing the query and check the host clocks independently. The local checks sampled HTTP dates and database time on one machine. They do not establish a safe drift tolerance across machines. A slow clock can extend eligibility and a fast clock can reject valid links early.

### Coordinated restore

1. Stop admission and all replicas, including consumers. Isolate the failed primary to prevent concurrent writes. Record the recovery point and any gap in delivery or identity history. Preserve available evidence of SMTP acceptance without collecting message bodies or credentials.
2. Restore a consistent PostgreSQL backup into an isolated target. Check migration history, user and credential state, active jobs, locks, retry deadlines and attempt history before starting the API. Apply only reviewed migrations appropriate for the deployed binary.
3. Restore the environment's protected Data Protection ring, retained keys and access to their encryption material. Preserve revocations. Verify `IdentityApi` as the application name, the activation purpose, the original `ConfirmationEmailPolicy:RecipientHashKey` secret version, shared policies and the trusted activation URL. Verify secret references without printing their values.
4. Reconcile changes after the snapshot before enabling workers. An older restore can revive consumed links, undo password or account changes, lose quota history or make already submitted mail appear pending. Resolve these discrepancies against trusted records. Keep affected accounts and jobs isolated if reconciliation is incomplete. Do not clear reservations or blindly replay SMTP. Restored authorizations with no result follow the existing uncertain-delivery recovery rules.
5. Verify UTC synchronization. Rehearse readiness, queue recovery and cross-replica activation on an isolated test copy with synthetic recipients and controlled SMTP. Workers start with the host unless maintenance is enabled. Never direct live pending jobs to a test sink, since acceptance would mark them sent. Once the recovered target is reconciled and its real SMTP configuration verified, start one replica with ingress restricted. Check readiness and delivery outcomes before bringing up the other replicas and reopening admission. Monitor failed jobs, queue age, quotas and unknown outcomes.

This exercise used a coordinated stop and a consistent snapshot. Production still needs tested encrypted backups, key recovery and propagation, failover and point-in-time recovery drills, and measured recovery time and data loss objectives. SMTP acceptance cannot be rolled back with PostgreSQL. The specialist timing assessment and production catalog qualification remain pending.

## Production hardening

### Deployment gates

1. Set `ASPNETCORE_ENVIRONMENT=Production` explicitly. Provide exact semicolon-separated `AllowedHosts`, a trusted proxy boundary, TLS, synchronized clocks and private network access to PostgreSQL. Development and Testing settings are unsuitable for public traffic. Only Development runs startup migrations. CI audits transitive NuGet packages and rejects high and critical advisories. Check current SDK, runtime and container advisories separately.
2. Mount a reviewed, read-only UTF-8 password catalog at `PasswordCatalog__Path`. Each line contains 64 hex characters representing SHA-256 of the exact UTF-8 password. Pin SHA-256 of the entire file in `PasswordCatalog__Sha256` and its ISO 8601 UTC publication date in `PasswordCatalog__PublishedAtUtc`. Deliver the pin and date independently via trusted deployment configuration. Verify the publisher signature, license, provenance, at least 3,000 frequent policy-compatible values, service-specific guesses and breached entries offline. A digest in a different algorithm cannot be converted directly. No corpus or plaintext passwords ship here.
3. Startup enforces at least 3,000 distinct entries in Production, age up to 90 days and file size up to 128 MiB. These bounds cannot establish coverage. Budget memory for the in-memory index. Monitor age, publish a verified replacement before expiry and restart replicas together. Outside Production a missing path disables screening. Login does not retroactively reject existing passwords. Native password storage is unchanged.
4. Supply secrets through a restricted deployment secret store. Keep PFX passwords, private keys, SMTP, database and client credentials outside build layers and logs. Retain the correct `ConfirmationEmailPolicy__RecipientHashKey` version with backups. Replacing it breaks quota continuity and credential-version comparisons. Require a coordinated transition preserving active windows before changing it.
5. Review the upgrade through `20261222090000_GuardSecurityAudit`. Apply once with a separate migration owner, using a trusted schema and search path. Remove schema creation, ownership, DDL, trigger management, DELETE and TRUNCATE privileges on audit history from runtime identities. Allow SELECT, INSERT and only the notification transfer columns for UPDATE. The trigger rejects historical updates and deletes and permits clearing an obligation only with its matching Outbox job. Archive a filtered projection independently with immutable retention and access controls. Never export protected destinations, token contents or secrets. Database owners retain privileged control.

### Rotation and emergency access

- Use an existing absolute shared directory at `DataProtection__KeysPath`, plus `DataProtection__Certificate__Path` and `DataProtection__Certificate__Password` for a dedicated RSA PFX. Only on the first isolated start of a new environment set `DataProtection__InitializeEmptyRing=true` on one node. Verify durable key creation and remove that permission before scaling. Never use it during recovery. Production checks for an empty ring, unwrapped key files and unreadable non-revoked keys. These checks cannot detect every missing historical key. Inventory key IDs separately.
- Set `DataProtection__PreviousCertificate__Path` and its password during rotation. Existing files are not automatically rewrapped. Retain the previous private key until all dependent material and backups have a tested migration path. Plan rewrapping before a second rotation. Migrate legacy plaintext rings offline under change control before enabling this profile. Never discard them to satisfy startup. See [Microsoft Data Protection](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/overview?view=aspnetcore-10.0).
- Use distinct RSA keys of at least 2048 bits. For OAuth the replacement must expire later than its still-valid predecessor. Close issuance, stage both sets on all replicas, refresh JWKS at every consumer and verify old refresh tokens and new signatures before reopening. Retain the old set through the last dependent lifetime plus skew and cache propagation. Remove it before certificate expiry. Treat compromise separately by revoking affected credentials. See [OpenIddict key selection](https://documentation.openiddict.com/configuration/encryption-and-signing-credentials).
- Register a separate client per API. Personal and administrative permissions are separate. Requesting `offline_access` or `prompt=consent` requires an antiforgery-protected decision bound to the session and request for five minutes. Silent requests requiring consent fail. Each new offline grant requires approval. Code exchange and refresh require exactly one original resource. Reducing scopes preserves that audience even after removing the last API scope. Reject conflicting resources and reauthorize legacy mixed grants. Independent JWT consumers must account for residual lifetime after revocation.
- TOTP consumption shares the locked user transaction and encrypted `AspNetUserTokens` state across replicas. A successful operation prevents reuse for three minutes across forms, including after enrolment. Rollbacks discard the reservation. Maintain UTC synchronization and alert well before ten seconds of database skew. A valid OTP with excessive skew fails operationally. The separate `OAuth__Limits__MfaRecovery` budget defaults to five POSTs per IP per replica per 15 minutes.
- Maintain two independently secured root accounts with offline recovery codes and distinct custodians. Require two-person approval, restricted access, external incident records, immediate alerts and post-use rotation. Rehearse normal MFA login and restoration regularly. Bootstrap cannot replace an existing root. Password plus one unused recovery code permits limited factor replacement. Total loss of factors and codes has no self-service or operator override. Keep access denied until an independent, previously established proofing process exists.

### Recovery and release evidence

Set `Maintenance=true` on every replica and drain any old processes before restoration. Only liveness returns 200. Readiness and business routes return 503. Provisioning, automatic migrations, automatic Data Protection key generation, delivery and cleanup remain off. Production startup still requires the catalog, certificate and readable key ring. Keep ingress closed. Follow the coordinated restore instructions above using encrypted backups and WAL. Run [ReviewRestoredSecurity.sql](Persistence/Scripts/ReviewRestoredSecurity.sql) with read-only access in isolation. Compare its aggregate inventory and individual records against trusted evidence outside the backup. Counts alone cannot establish correctness.

Reconcile root membership, suspension, credential changes, consumed recovery codes and OTPs, pending address changes, revocations, lost quotas and delivery outcomes. Contain affected accounts, invalidate stale sessions and grants, and quarantine uncertain jobs until reviewed. Never infer acceptance from a missing SMTP result. If evidence is missing, keep the affected service offline. Disable maintenance on one isolated replica only after approval, then validate recovery before admitting traffic.

Monitor `identity.security.totp.rejected_reuse`, `identity.activation.producer.wait` (successful lock acquisition duration in seconds), `identity.activation.queue.pending_notices` and `identity.activation.queue.oldest_notice` (seconds). Sum counter deltas and merge histograms. Use the latest healthy replica or maximum for shared gauges. Investigate growing backlog, orphaned notices, persistent lock waits and replay spikes.

The final Phase 8 Release run passed 327 tests, including the previous 319 and a regression for audience preservation during scope reduction, with zero skips. Local tests use synthetic catalogs, independent ASP.NET TestServer hosts, real PostgreSQL, simulated SMTP and temporary certificates. They cover concurrent and cross-form TOTP reuse, password rejection across all three operations, consent denial and tampering, refresh across certificate rollover, protected ring recovery, maintenance and the audit trigger. The recovery inventory ran on disposable data. A populated migration test covers the upgrade path. This campaign did not exercise a live disaster recovery cutover. Before release verify the target gateway's shared abuse limits and proxy trust, distributed clock offsets, restore and failover objectives, alert delivery, container patches, SMTP, browser flows, key propagation and final OTLP redaction. Run the [OpenID conformance suite](https://openid.net/certification/connect_op_testing/) for supported profiles and an independent security review including timing channels. Neither certification nor timing resistance follows from the local suite.

## Health and production limitations

**HTTP diagnostics.** Local checks correlated error responses with Serilog and OpenTelemetry using TestServer. The Kestrel registration checks found no submitted credentials, confirmation tokens or user IDs in responses, captured logs or traces. Before deployment, verify redaction across the deployed host, reverse proxies, other logging scopes and the OTLP collector. Restrict access to diagnostics and set retention limits.

**Email delivery.** Mailpit is for development only. Before deployment, verify the sending domain and test the chosen provider's TLS certificate chain, SMTPUTF8 support, delivery and bounce handling. SMTP acceptance alone cannot guarantee inbox delivery. A timeout after submitting a message can leave delivery uncertain. Retrying blindly can send duplicates.

Registration and resend persist work without waiting for SMTP. Recipient and shared budgets count durable SMTP authorizations. Monitor queue saturation, cleanup failures and unresolved attempts.

**Activation links.** The frontend is still pending. Use HTTPS and keep fragments and request bodies out of analytics, proxy logs and traces. Include invalid links and missing accounts in the specialist review.

Delivery metrics work independently of HTTP traces. Local validation inspected OTLP traces and metrics received over HTTP/protobuf from Kestrel behind a temporary reverse proxy. External instrumentation agents, proxy access logs and collector processors can capture or reintroduce addresses, headers and URLs outside IdentityApi's sanitization. Inspect the final data at the destination after deployment and whenever those components change.

`/health/live` checks only process availability. `/health/ready` reuses ApplicationDbContext connectivity and returns native Healthy/Unhealthy text with 200/503. Neither endpoint checks business behavior or pending migrations. Development migrations run before the endpoints become available. No custom retry policy, health publisher, container-level API healthcheck or automatic restart mechanism is configured.

Authentication and administration require the Phase 6 configuration above. Production still requires managed secrets, network restrictions, TLS, explicit migrations and appropriate logging access/retention.

## Licenses

IdentityApi retains the original ApiBase MIT license and copyright notice in LICENSE. Dependencies retain their own licenses, including [Mediator MIT](https://github.com/martinothamar/Mediator/blob/v3.0.2/LICENSE), [Serilog Apache 2.0](https://github.com/serilog/serilog/blob/dev/LICENSE) and [OpenTelemetry Apache 2.0](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/LICENSE.TXT). Preserve applicable notices when redistributing.
