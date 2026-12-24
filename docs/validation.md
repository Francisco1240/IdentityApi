# Validation evidence and limits

These are local observations from separate campaigns. They are not certification or production targets. See [test commands](development.md#tests-and-ci), [release gates](deployment.md#release-checks) and [recovery](deployment.md#coordinated-restore).

## Consolidation release check

On 2026-12-23 the local Release build reported zero warnings and errors. All 333 tests passed with zero skips in 2 min 36 s. The 111 OAuth and configuration cases also passed with the class and method order reversed using temporary xUnit orderers. The production configuration tests exercise the same startup checks directly so that a disposed service provider cannot mask the cause of rejection. Valid production configurations still start through the normal host.

- The PostgreSQL fixture used a new disposable database. It exercised the migration chain, upgrades from populated schemas, concurrent writes, rollback, lost commit replies, recovery of abandoned work, cross-host activation and key rotation. EF Core reported no pending model changes.
- The generated OpenAPI check covers 18 protected operations. HTTP and database telemetry, sanitized diagnostics, email preparation categories, deployment gauges and administrative lock timings were tested locally. The NuGet scan found no known vulnerable direct or transitive packages in the seven projects against the sources available at review time.
- Compared with `edd35a7`, production C# grew from 132 files / 6,435 lines to 140 / 6,792. Tests grew from 57 / 8,210 to 62 / 8,565, with 327 previously reported cases. Counts include blank lines and comments and exclude EF migrations and snapshots. The largest OAuth test file fell from 462 to 257 lines. The six suites share a per-case host helper. The project and package set stayed unchanged.
- The current run used local application hosts and test doubles for transport failures. Earlier Kestrel and OTLP exercises are listed separately. Production capacity, end-to-end collector redaction, restore objectives, distributed ingress controls, key propagation, catalog quality, external SMTP and browser interoperability still need deployment-specific checks. Independent timing and OpenID evaluations remain open.

## Automated coverage

The isolated PostgreSQL tests cover migrations, cleanup, readiness, telemetry, Identity and uniqueness. Registration and activation cases check rejection of the old payload, passwordless creation, duplicate handling, expiry and renewal, password validation, single-use links and concurrent activations with different passwords. Run them against disposable databases before deployment. Outbox tests inject job insert failures on creation and renewal, check rollback and sanitized logs, race concurrent resends, retain terminal history and verify deletion by cascade.

PostgreSQL transport tests invoke delivery explicitly with a recording sender. They verify stored recipients, token validity, skipped deliveries, safe sender failures and cancellation independently of scheduling.

The concurrency test verifies that exactly one account persists and the other command returns a conflict. The losing context detaches the rejected user, keeps an unrelated role tracked and successfully saves a change to that role. The registration tests also check captured Serilog events for the supplied passwords and stored password hashes.

The PostgreSQL regression test uses the registration and resend endpoints, the outbox processor and the actual activation endpoint. It creates a successor key via the native key manager and reloads the ring on a new host. Hosts missing the issuing key, using an independent ring or using another application name return the same `400 AccountActivation.InvalidLink` and leave the account pending. This response does not distinguish a deployment mismatch from an invalid link. Check the deployment before requesting a new email.

The PostgreSQL cases exercise the code and PKCE round trip, client credentials, lockout, MFA enrollment, refresh replay, explicit revocation, role and user administration, version preconditions, root races and rollback on audit failure. Membership contention includes duplicate revocation and assignment against revocation or rename. Separate rename tests cover concurrent edits and deletion after validation.

OAuth tests check S256-only discovery, rejection of plain PKCE, persisted absolute refresh expiry across rotation, rate limits before client authentication and per actor, and HTTP 404 with OAuth off. Administrative writes now recheck token expiry and MFA freshness after the advisory lock. A regression test advances the clock while the request waits and verifies that the stale write is denied but reading remains possible.

The local suite exercises protected HTTP forms, independent devices, offline revocation, MFA replacement and recovery, competing resets, dual approvals, suspension versus refresh, notification saturation, audit rollback, log and trace markers, controlled SMTP and an upgrade from populated Phase 6 data in a temporary schema.

Local tests use synthetic catalogs, independent ASP.NET TestServer hosts, real PostgreSQL, simulated SMTP and temporary certificates. They cover concurrent and cross-form TOTP reuse, password rejection across all three operations, consent denial and tampering, refresh across certificate rollover, protected ring recovery, maintenance and the audit trigger. The recovery inventory ran on disposable data. A populated migration test covers the upgrade path. This campaign did not exercise a live disaster recovery cutover. Before release verify the target gateway's shared abuse limits and proxy trust, distributed clock offsets, restore and failover objectives, alert delivery, container patches, SMTP, browser flows, key propagation and final OTLP redaction. Run the [OpenID conformance suite](https://openid.net/certification/connect_op_testing/) for supported profiles and an independent security review including timing channels. Neither certification nor timing resistance follows from the local suite.

### PostgreSQL recovery and ambiguous commits

Tests interrupted registration with its outbox job, renewal with job replacement, activation, SMTP authorization and delivery completion. A deferred trigger terminated the session before commit. In separate cases a local relay withheld the successful reply until PostgreSQL reported an idle session, then disconnected the client. Independent database reads verified rollback in the first case and the complete change in the second. No partial writes, orphaned registrations or duplicate jobs were observed.

A connection error alone cannot tell the caller whether PostgreSQL committed. Reconcile persisted state before considering a retry. The tests do not establish that replaying an ambiguous transaction is safe.

Rolled-back authorization consumed no quota. When authorization committed but its reply was lost, one attempt counted against quota and the worker did not start SMTP. After lease expiry, recovery marked that attempt `DeliveryUnknown` without resending. The same recovery applied when a prolonged database outage prevented recording acceptance by the test sender. A committed acceptance remained `Sent` despite a lost reply. These checks do not guarantee exactly-once SMTP delivery.

## Local integration evidence

Local verification also stopped all Kestrel processes after SMTP acceptance, then verified rejection with an isolated ring and activation after restoring the shared ring on two replicas. The check covers a controlled rotation with retained keys. It does not establish automatic key propagation times, recovery of deleted or revoked keys, or behavior during a storage outage. Verify the production key store and backup restoration separately.

A disposable populated upgrade preserved a pre-existing role. Two local Kestrel processes behind a TLS proxy shared PostgreSQL and signing material. A Node client verified a service access token with the advertised JWKS before and after replacing a replica. Sixteen sequential local client credential requests alternating between replicas had a median of 17 ms and maximum of 337 ms. This is a smoke measurement, not a load target. Synthetic credential, access token, IP, query and user agent markers were absent from captured application logs and OTLP trace and metric exports in that scenario. Interactive tests used HTTP clients with cookies and forms. Real browser, external client and production infrastructure validation remain necessary.

Two Kestrel replicas behind a temporary reverse proxy shared a disposable PostgreSQL database. The local SMTP server accepted one activation message. The second replica activated the account, and the first rejected link reuse. Duplicate registration and suppressed resends returned empty 204 responses without generating another delivery. Forged forwarding headers failed to bypass the IP limit. Health checks remained available during throttling.

The final check found none of the synthetic sensitive markers in Serilog output or the 38 OTLP batches inspected. The receiver retained HTTP route templates, status codes, delivery metrics and rate limiting metrics. These results apply to the local configuration tested.

Two Release Kestrel processes ran in Development behind a temporary HTTPS reverse proxy with PostgreSQL 18.7, controlled loopback SMTP and a local OTLP receiver. The exercise used a one-job capacity, shorter delivery intervals and synthetic accounts. These settings were confined to the exercise.

- The proxy handled 39 requests across all three user routes, OpenAPI and both health checks. Checks included empty 204 responses, invalid input and replay, 16 KiB enforcement, unsupported media types, local 429 responses, an injected persistence failure (500) and shared saturation (503). Activation and readiness remained available at capacity.
- After stopping both replicas, a logical dump was restored into a new database. User, job, attempt and migration records matched the snapshot. Both replicas restarted with a copy of the original key ring, the same recipient HMAC key and matching policies. The stored password hash survived. A still-valid link worked once across replicas and an already consumed link stayed invalid. The scheduled retry respected its stored deadline. The uncertain delivery was not automatically resent. Recipient quota and cooldown still suppressed requests.
- The idempotent EF script ran twice on a fresh database and twice on a populated prior schema. All migrations under test were recorded once and the existing reservation survived the upgrade.
- No selected synthetic markers were found in the 83 captured application log lines, 112 OTLP trace batches or 131 metric batches. HTTP route templates, status attributes and delivery and rate limit metrics remained visible. This was a local sample. Review the actual ingress, collector and storage pipeline separately.

### Earlier HTTP capacity exercise

The producer lock serializes admission across all replicas. Adding API processes does not remove this bottleneck. Monitor PostgreSQL lock waits alongside request latency, 429/503 rates, queue occupancy and the age of pending work. Preserve atomic admission when investigating slowdowns.

The capacity exercise used two local Kestrel processes and PostgreSQL 18.7. In 6,048 measured resend requests against already queued work, the capacity check averaged under 0.5 ms in each run at 4,000, 4,750 and 5,000 active jobs. With eight concurrent requests at 80–95% occupancy, the advisory lock statement averaged about 31–38 ms. At 100%, early 503 responses did less work. Admission resumed when workers released slots. These local figures describe this workload only. The benchmark raised HTTP window limits after testing the defaults separately.

## Consolidation measurements

These local samples describe the test host and PostgreSQL 18.7 in Docker. They are neither production service objectives nor an assessment of timing-channel resistance.

### Outbox admission

Two independent application hosts shared the database and recipient HMAC key. Each run used 16 warm-up operations followed by 320 synthetic resends without a matching account, alternating between the hosts. Consumers were disabled to keep occupancy stable. Times come from `identity.activation.producer.wait` and include the advisory lock command round trip. Throughput covers the entire scheduler call and scope, excluding HTTP and SMTP.

| Active jobs / 5,000 | Concurrent callers | Median wait (ms) | p95 wait (ms) | Calls/s |
|---|---:|---:|---:|---:|
| 0 | 1 | 0.81 | 1.51 | 135 |
| 0 | 8 | 36.16 | 66.71 | 171 |
| 4,750 | 1 | 0.72 | 1.20 | 154 |
| 4,750 | 8 | 35.40 | 43.38 | 190 |

Contention grows with concurrency. These short runs do not establish an occupancy trend or a throughput ceiling. Retain the global transaction lock for atomic queue admission. Before replacing it, measure actual producer mixes, waits and request budget violations on the target hardware. See [monitoring](observability.md).

### Session and grant queries

A disposable migrated database contained 10,000 synthetic users, 100,240 sessions, one authorization per session and two tokens per authorization. One cookie per user was live. In the first dataset each grant had one valid unexpired token. The second dataset also included revoked grants, expired tokens and missing session properties for the heavy account. After `ANALYZE`, run `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)` for the first 50 sessions, alternating both SQL forms with grant and token lookups. Each cell reports median / p95 execution time in ms over 21 samples after two warm-ups. Planning, transport and application processing are excluded.

| History | Correlated EXISTS | Subject-scoped IN | Grant + token validation | Valid grants by subject |
|---|---:|---:|---:|---:|
| 10 sessions | 0.134 / 0.223 | 0.140 / 0.260 | 0.037 / 0.075 | 0.034 / 0.066 |
| 250 sessions | 191.923 / 248.236 | 1.026 / 1.623 | 0.045 / 0.111 | 0.067 / 0.164 |
| 250 sessions, mixed | 30.501 / 35.484 | 0.674 / 1.046 | 0.038 / 0.065 | 0.057 / 0.114 |

The heavy mixed plan changed from a parallel sequential scan with JIT to indexed access without JIT (2,599 versus 564 shared buffer hits). The small history showed no consistent gain. `AccountSessions.ListAsync` now lets the planner compute the live session identifiers independently of the outer row. Validity, subject, revocation, expiry, ordering and pagination rules remain intact. The mixed-data comparison matched ordered IDs at offsets 0, 50, 100 and 200. The last column measures the subject/status SQL lookup only, excluding OpenIddict materialization and revocation writes. No new indexes, global planner changes or schema changes were justified.
