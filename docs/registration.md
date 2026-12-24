# Registration and activation

RequireUniqueEmail is enabled. Identity validates Email and checks its normalized value; PostgreSQL enforces uniqueness through EmailIndex on the current schema. AllowedUserNameCharacters is empty to disable the default ASCII whitelist, which otherwise rejects valid email characters such as apostrophes and international characters. The native user validator still rejects blank usernames and validates email; this does not enforce UserName = Email or verify mailbox ownership. The RegisterUser use case sets UserName = Email.

## Registration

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

Responses use `Cache-Control: no-store`. The controller maps `Registration.AccountAlreadyExists` to the same 204 as success. Keep access restricted pending the [specialist timing review](deployment.md#release-checks).

### POST /api/users/resend-confirmation

Send the required `email` field in a JSON body over HTTPS. OpenAPI marks the address as write-only. Successful admission returns an empty 204 regardless of account state. Transient scheduling unavailability returns 503. Invalid input returns 400 ProblemDetails, unsupported media types return 415 and unexpected server errors return a generic 500. Responses use `Cache-Control: no-store`. Timing differences and abuse controls remain production concerns.

Mediator dispatches the internal `ResendEmailConfirmationCommand`. The handler trims the email, checks the 256 UTF-16 unit limit and uses the framework's `EmailAddressAttribute` for basic syntax validation. Invalid input returns the existing required, length or format validation error before any account lookup. The command hides the address from public properties, JSON and string formatting. Keep the command payload and recipient out of logs, traces and metric labels.

The handler passes the trimmed address to `IConfirmationEmailScheduler`. The scheduler locks the account by its Identity-normalized address, checks recipient history and conditionally inserts a pending job in one transaction. An active-job conflict is a successful no-op. Missing, expired, unmanaged and confirmed accounts do not enqueue work. No request extends registration lifetime. Unexpected failures are surfaced via the sanitized error handler.

## Account activation

Identity uses the native Data Protection provider with purpose `IdentityApi.AccountActivation.v1`. Links expire after 24 hours or at the end of the pending registration, whichever comes first. Multiple links may coexist until activation. The previous confirmation purpose cannot authorize password creation.

Sign-in requires a confirmed, activated account. Pending accounts cannot authenticate.

### POST /api/users/activate

This replaces `/api/users/confirm-email`. The frontend reads `userId` (UUID) and `code` from the URL fragment, removes it from browser history, collects a new password and submits all three fields (`userId`, `code`, `password`) as write-only JSON over HTTPS. A GET must never activate the account. The canonical unpadded Base64Url code is limited to 4,096 characters.

The first successful activation returns an empty 204 without signing in. Missing accounts, ineligible accounts, malformed, expired, wrong-purpose or consumed links return the same 400 `AccountActivation.InvalidLink`. Password errors (`Registration.PasswordRequired`, `Registration.PasswordTooShort`, `Registration.PasswordTooLong`, `AccountActivation.PasswordCompromised`) are returned only after validating the link. Correct the password and retry with the same link. Malformed JSON returns a sanitized 400. Unsupported media types return 415 and unexpected failures return 500.

`ActivateAccountCommand` delegates to the scoped `IAccountActivationService`. After verifying the token, the adapter sets EmailConfirmed, clears the expiry in memory and calls `AddPasswordAsync`. Identity validates and hashes the unchanged password, rotates the security stamp and persists the entire transition in one EF update guarded by ConcurrencyStamp. Failed writes are detached. A concurrent winner invalidates every outstanding link. Replaying an activation cannot replace the password.

`Registration` settings are validated at startup. `LifetimeDays` defaults to 7 (1–365), `CleanupIntervalHours` to 24 (1–168) and `CleanupBatchSize` to 100 (1–1000). Expiry is checked during activation and delivery even before physical deletion. The worker runs after each interval and deletes expired, unconfirmed, passwordless preregistrations in batches, excluding users with roles, claims, external logins or stored tokens. Failures are retried on the next interval.

WebApi sets the Data Protection application name to `IdentityApi`. Outside Production and Compose, omitting `DataProtection:KeysPath` uses the framework's default key storage. Compose mounts the dedicated keys volume at `/var/identityapi/keys` and sets `DataProtection__KeysPath` to its `ring` subdirectory. On first mount, a new volume inherits the directory prepared in the image for `APP_UID` with mode `0700`. Keep the volume across API replacements. Losing the keys invalidates outstanding tokens.

**Pending before production — Data Protection keys.** The development volume provides persistence and filesystem permissions. Configure explicit encryption at rest and protected backups before deployment. Replicas in the same environment must share a key ring. Isolate key storage across environments and from ApiBase. Never commit keys or log token values.

### Activation links across restarts and key rotation

All replicas must use the same durable Data Protection key ring, application name `IdentityApi` and activation purpose `IdentityApi.AccountActivation.v1`. Configure `DataProtection:KeysPath` on each host to point to shared, access-controlled storage. A database backup alone cannot recover outstanding links. Preserve the original keys and access to their encryption material. The recipient HMAC secret serves a separate purpose and cannot recover links.

Normal rotation keeps older keys available to validate unexpired links. A resend can issue another valid link without extending the registration. The first successful activation sets the password, confirms the email and rotates the security stamp in one update. All outstanding links for that registration then fail, including links issued under different keys.

## User request limits

ASP.NET Core applies global and endpoint concurrency limits and a sliding window per endpoint and peer IP before MVC. Invalid requests also consume IP permits. There is no waiting queue. The global limit of 32 simultaneous requests is shared with the OAuth and account branches when enabled, with separate caps of 4 registrations and 4 activations. Both health checks bypass these limits.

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

See [trusted proxies](deployment.md#trusted-reverse-proxies) and [delivery and retries](email.md).
