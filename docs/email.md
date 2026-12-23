# Transactional email

[Deployment and upgrades](deployment.md#database-upgrades) · [Metrics and alerts](observability.md#delivery-metrics-and-suggested-alerts)

## Activation outbox

The scoped EF Identity store and UserRegistrationService share one ApplicationDbContext. On creation, the adapter stages a job with the new user ID before calling `UserManager.CreateAsync`. Within the admission transaction, the store’s SaveChanges inserts the user and dependent job in foreign-key order. Keep the store's automatic save and EF transaction behavior enabled. Rejecting the user detaches the staged job. Renewal uses the admission transaction for the optimistic stamp/expiry update, cancellation of previous active jobs and insertion of the replacement. Rollback leaves the previous generation intact.

`ConfirmationEmailJobs` stores Id, UserId, RegistrationExpiresAtUtc, CreatedAtUtc, AttemptCount, NextAttemptAtUtc, Status and optional CompletedAtUtc. Processing rows alone have a LockId and LockedUntilUtc. A failed job can carry a FailureCode from a closed list. Activation jobs contain no mailbox or credential data. Security jobs include a purpose, optional request reference, credential version digest and protected notice recipient. The existing RegistrationExpiresAtUtc column holds the job deadline. Status values are Pending (0), Processing (1), Sent (2), Failed (3) and Cancelled (4). Only terminal rows have a completion time. A partial unique index permits one active activation row (0 or 1) per user. Other indexes order pending work and user history. User deletion cascades to its jobs.

### Capacity and retention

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

Before SMTP authorization, a transient PostgreSQL preparation failure allows one immediate retry within the original 30-second delivery budget. The worker repeats the untracked eligibility read, including the lock ID, lease and registration expiry checks. Preparation consumes no quota, does not increment `AttemptCount` and never schedules a persistent retry. Non-recoverable preparation errors close the job with `PermanentFailure`. Exhausted transient preparation failures and budget expiry close it with `TransientFailure`. These job outcomes have no SMTP attempt. Ineligible accounts and shutdown retain their separate cancellation and lease handling. If preparation fails twice, the job closes and an explicit resend remains possible for eligible accounts. Authorization and SMTP are outside this retry. A lost authorization reply never triggers a second authorization or a send.

`ConfirmationEmailRetryPolicy` doubles `InitialRetryDelay` (one minute) after each retryable failure up to `MaxRetryDelay` (15 minutes). It samples uniformly within ±`JitterPercentage` (20%) of the capped delay, bounded by the recipient cooldown and maximum delay. PostgreSQL persists the resulting deadline in NextAttemptAtUtc. The consumer immediately moves on. Every retry needs a fresh reservation and authorization under all limits. A deadline at or beyond registration expiry cancels the job.

The expiry snapshot identifies the registration generation at PostgreSQL timestamp precision. Activation clears the user's expiry. Renewal atomically cancels active jobs, clears their reservations and stages the replacement. A link already in transit can become obsolete. Activation still checks eligibility and the native Identity token.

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

### Shared mail and operational limits

The existing worker and attempt ledger cover all purposes. Recovery uses a domain-separated HMAC of the credential version. Approval jobs also reference the request. Tokens, links and message bodies are never stored in the Outbox. Activation and reset each permit one active job per account. Security notices carry a protected snapshot of the intended mailbox so later address changes cannot redirect them.

- `OAuth__Limits__Recovery` defaults to five forgot-password submissions per IP per 15 minutes per replica. Under `ConfirmationEmailPolicy`, `RecoveryCooldown` defaults to five minutes, `RecoveryHourlyLimit` to 3, `RecoveryDailyLimit` to 5 and `EmailChangeHourlyLimit` to 3 requests per account. Recovery attempts also consume the existing shared recipient and global budgets. Retain request audit rows throughout the quota window.
- Defensive operations remain available when the queue is full. The audit event stores a pending obligation with an encrypted recipient. The worker transfers it to a seven-day job and clears the pending fields in one transaction. A pending notice for an existing account reserves the last slot ahead of ordinary admission. If a restore or manual deletion leaves an obligation without its account, the worker skips it and retains it for operator reconciliation. Investigate before any manual delivery. Watch the count and oldest age of `SecurityAuditEvents` with non-null `PendingNotification`, failed transfers and terminal delivery failures. Exclude pending rows from archival. Queue capacity limits active jobs only. A prolonged outage can accumulate obligations.
- Account locks serialize lifecycle changes with grant and token issuance. OpenIddict response events commit before the protocol reply. A lost reply can still leave a committed change. Reconcile state before retrying. SMTP already authorized can finish after cancellation. Obsolete codes are rejected and uncertain deliveries retain the existing no-automatic-retry policy. No guarantee of inbox delivery or exactly-once SMTP.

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
