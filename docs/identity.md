# Authentication, administration and account lifecycle

## OAuth and OpenID Connect

OpenIddict 7.10.1 runs in WebApi with EF Core 10 and PostgreSQL in Persistence. The integration uses the server, ASP.NET Core validation, local server integration and EF stores. The explicit Microsoft.Bcl.Cryptography 10.0.16 reference supersedes vulnerable transitive 10.0.2 (GHSA-jhxf-6qff-p2jg).

Follow [secure deployment](deployment.md) before enabling OAuth. The protected API contract uses the authorization code flow with S256 PKCE. Generate OpenAPI through the application’s Swagger provider or use Swagger UI in Development. Every scope listed together for an operation is required. Bearer challenges may return an empty body.

1. Keep `OAuth__Enabled=false` until TLS, proxy trust, exact AllowedHosts, clock synchronization and the external HTTPS issuer are configured consistently. This switch hides account pages and protocol and administrative controllers. Public registration, activation, resend and health endpoints remain available. Keep ingress closed to untrusted callers during provisioning.
2. Mount a persistent, protected Data Protection ring shared by replicas at `DataProtection__KeysPath`. It protects cookies, activation links, MFA setup and per-user encrypted authenticator seeds. A lost ring can prevent MFA sign-in. Never fall back to an unprotected seed.
3. Supply different RSA signing and encryption PFX files via `OAuth__Signing__Path` and `OAuth__Encryption__Path` with their respective `__Password` secrets. Use managed private key storage or protected files, preferably RSA 3072 or stronger. TLS uses a separate certificate. Development alone may opt into `OAuth__DevelopmentCertificates=true`. Rotate before expiry using `PreviousSigning` and `PreviousEncryption` with the same structure. Ensure every node trusts both sets before switching issuance. Account for OpenIddict certificate selection, JWKS cache duration, token lifetime and clock skew. Retire old credentials only after dependent artifacts are no longer valid.
4. Configure the issuer as an HTTPS origin. Provision first-party clients once from a restricted operator environment. Example environment keys, without secrets:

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
- `/account/logout` and `/connect/endsession` require confirmation by POST. Session logout revokes authorizations linked to that cookie. A temporary login lockout still allows defensive logout and session revocation. The cookie must remain authentic, unexpired and bound to the active account, session and current security stamp. API revocations still require the appropriate scope, valid token and grant. Suspension, pending activation and ordinary sign-in restrictions remain in force. Sign out everywhere rotates the security stamp and revokes subject grants and tokens. Local validation checks token and authorization entries. Independent offline validators may accept a previously issued access token until expiry. Require central validation before promising immediate revocation externally.
- See `OAuth` in appsettings.json for lifetimes, lockout and per-minute limits. IP controls run before authentication. Administrative read and write limits also partition on the authenticated subject. Limits are local to each replica. The cleanup worker invokes native token and grant pruning every 12 hours with a 31-day age threshold.

- Register a separate client per API. Personal and administrative permissions are separate. Requesting `offline_access` or `prompt=consent` requires an antiforgery-protected decision bound to the session and request for five minutes. Silent requests requiring consent fail. Each new offline grant requires approval. Code exchange and refresh require exactly one original resource. Reducing scopes preserves that audience even after removing the last API scope. Reject conflicting resources and reauthorize legacy mixed grants. Independent JWT consumers must account for residual lifetime after revocation.

## Global roles and users

Administrative Mediator requests require an authorized actor even in process. Missing actors and unknown operations are denied. With OAuth disabled there is no administrative actor or administrative HTTP surface. The explicit operator commands for client provisioning and first-root bootstrap retain their separate checks. No default grants are created.

- `GetUsersQuery`, `GetUserByIdQuery`, `GetRolesQuery`, `GetRoleByIdQuery` and `GetUsersByRoleQuery` return projected DTOs without hashes, stamps or tokens. Email is personal data. Do not log DTOs or commands.
- Pages start at 1, default to 20 items and accept 1–100. Offset overflow is rejected. Ordering uses normalized email or role name followed by ID. Counts and items are separate reads under READ COMMITTED. Concurrent changes can shift page boundaries. User detail includes all current roles.
- `CreateRoleCommand`, `RenameRoleCommand` and `DeleteRoleCommand` use RoleManager. Names are trimmed, free of control characters and limited to 256 UTF-16 units before and after Identity normalization. The unique normalized index arbitrates concurrent creation. A rename uses Identity optimistic concurrency. Deletion locks the role and refuses to cascade through memberships or claims.
- `AssignRoleCommand` and `RevokeRoleCommand` address users and roles by GUID. Membership changes use UserManager within the guard transaction. Repeating the requested state succeeds without updating the user. Only active, unsuspended accounts with a confirmed email and password may receive roles. Removal remains available for inactive users.

Use a clean scoped context for each command. Unrelated pending writes cause a conflict. Failed operations return stable application errors. A lost commit reply can still leave a committed change. Reconcile current state before repeating a write. Registration and email delivery remain separate.

Role names alone confer no administrative authority. All memberships are global, without product or tenant isolation. Never delegate an ordinary role that a downstream application interprets as a platform administrator.

### Administrative access

Activate an account through the normal email flow, verify the operator independently, enroll MFA and approve its immutable GUID. Run `dotnet WebApi.dll --bootstrap-root <verified-guid>` from a restricted console. There is no public bootstrap API or default password. The operation serializes with administrator changes, rejects a different first administrator, creates the two protected roles and writes an audit record. Reauthenticate after provisioning. Establish a second independently secured root for recovery.

| Operation under /api/admin | Scope |
| --- | --- |
| GET users | identity.users.read |
| GET users/{userId}, GET roles/{roleId}/users | identity.users.read and identity.roles.read |
| GET roles, GET roles/{roleId} | identity.roles.read |
| POST roles, PUT or DELETE roles/{roleId} | identity.roles.manage |
| PUT or DELETE users/{userId}/roles/{roleId} | identity.memberships.manage |
| PUT or DELETE users/{userId}/suspension | identity.users.suspend |
| POST users/{userId}/unlock | identity.users.unlock |
| DELETE users/{userId}/sessions | identity.users.sessions.revoke |

The typed operation guard checks the same scopes as the HTTP routes, including both read permissions for user detail and member lists. Audit action names remain stable. Use an Admin client, Bearer token for `identity-api`, MFA and current membership in Identity.Root or Identity.Admin. Writes require authentication within 15 minutes. Role writes take a JSON name. Supply the strong ETag from GET role as If-Match on rename or deletion (428 missing, 412 stale). Successful creation returns 201 and Location, other writes return 204. Existing administrative errors map to sanitized ProblemDetails.

Protected roles have fixed GUIDs. Ordinary role CRUD cannot modify them. Only a different operational root may change protected memberships. Self-changes are forbidden and protected assignments require MFA. Administrative writes serialize under PostgreSQL transaction lock (600, 1), recheck actor authority and commit the mutation, membership revocations and audit together. This favors integrity over high write throughput. The audit stores action, actor, client, targets, time and correlation for committed operations. Restrict read/delete privileges. Request diagnostics cover failures separately.

The guard owns the write transaction. It locks the actor before the target and then pins the role when applicable. The operation reuses the locked account, the role checked against the ETag and the membership snapshot only within that transaction. A real membership change revokes credentials before Identity releases the tracked user. A repeated assignment or removal preserves the stamp. Deletion still checks members and claims after acquiring the role lock.

Administrative actions require the existing MFA and freshness policy, prohibit self-targeting and require a different operational root for privileged targets. Authority is rechecked after acquiring locks. Pending accounts cannot be unlocked into active accounts. Suspension persists until explicit reactivation. Unlocking preserves suspension and reactivation preserves temporary lockout. Reactivation never restores previous sessions. Maintain two independently secured roots because temporary lockout or key loss can still prevent operator access.

## Personal account

Provision personal scopes explicitly, for example `OAuth__Clients__portal__Scopes__0=identity.account.read`. These routes accept interactive bearer credentials for `identity-api`. The subject comes from the token. Service clients cannot request these scopes. Use the configured HTTPS origin or a trusted back end.

| Method and route | Scope | Result |
| --- | --- | --- |
| GET /api/account | identity.account.read | Own ID, email, confirmation, MFA and password flags |
| GET /api/account/sessions?page=1 | identity.sessions.read | Up to 50 sessions ordered by sign-in time and ID |
| DELETE /api/account/sessions/{sessionId} | identity.sessions.manage | 204, scoped to the caller |
| DELETE /api/account/sessions | identity.sessions.manage | 204, including the caller and offline grants |

Every interactive login records a `UserSessions` row. Cookie validity requires a live row, current stamp and eligible account. The listed expiry is the cookie deadline. A session remains visible and revocable while a valid token and grant remain linked to it. Individual logout revokes that session's grants and tokens. The cleanup worker retains rows for 31 days beyond cookie expiry to cover the maximum offline lifetime. No raw cookies, bearer tokens or IPs are stored in this table.

### Forms and credentials

Passwords must contain 15 to 128 Unicode scalar values (code points, not UTF-16 units or grapheme clusters). A single length and catalog validator replaces the default validator, with no digit, case, symbol or distinct-character requirements. Spaces and Unicode are checked without trimming, normalization or truncation. The catalog can reject whole values, including whitespace-only passwords. Identity retains its native PasswordHasher and hash verification. There are no seeded accounts.

**Local password screening.** The Identity validator checks the complete password on activation, change and reset. A trusted catalog is mandatory in Production. Operators supply and refresh the data as described in [Password catalog](deployment.md#password-catalog). See [NIST SP 800-63B-4](https://pages.nist.gov/800-63-4/sp800-63b.html#passwordver) and [OWASP ASVS 6.2.4 and 6.2.12](https://github.com/OWASP/ASVS/blob/v5.0.0/5.0/en/0x15-V6-Authentication.md).

Use HTTPS and antiforgery-protected POST forms under `/account`. Sensitive responses use no-store. The signed-in page links to security settings. Password and email changes and MFA management require the current password and the current authenticator code when enabled. The MFA setup proof lasts up to `OAuth__ReauthenticationMinutes` (default and maximum 5). Security changes rotate the stamp, invalidate pending credential work and revoke all sessions, grants and tokens atomically with the audit and notice obligation. Sign in again after changes.

- `change-password` uses the activation password policy. `forgot-password` gives a uniform response even for suppressed or ineligible requests. `reset-password` requires the private email code, new password and TOTP if enabled. Temporary lockout must expire or be cleared first. Neither flow signs users in.
- `change-email` stages a single encrypted destination in `PendingEmailChanges`. A new request supersedes the old one. `confirm-email-change` accepts a code bound to the request, purpose, account, stamp and deadline. Privileged accounts require distinct approvals from both mailboxes in either order. Others receive a notice at the previous address. The old identity remains authoritative until final confirmation. Email and username, including normalized values, change together under existing uniqueness constraints. Both addresses receive completion notices.
- Password recovery and email confirmation codes are generated at delivery with a 30-minute maximum from scheduling. The message directs users to a fixed issuer URL and a separate private code for the POST body. Keep codes out of URLs, logs and support tickets. The activation provider and its lifetime are unchanged.
- Enroll under `mfa`, then sign in and use `mfa/recovery-codes` to generate ten single-use backup codes. Save them offline immediately. Regeneration replaces the set. `mfa/replace` preserves the prior seed until a new TOTP is verified. `mfa/disable` is forbidden for privileged accounts. Replacement and disabling invalidate existing backup codes.
- `mfa/recover` consumes a backup code with the current password. It revokes sessions and issues a separate Secure, HttpOnly, SameSite=Strict recovery cookie for at most ten minutes. This cookie can only finish replacement. Successful completion, global revocation or another stamp change invalidates the proof. An interrupted recovery consumes the code and leaves the old factor in place. Use another backup code or a verified operator process. Data Protection protects seeds, recovery codes, destinations and temporary proofs.

Razor Pages handle forms, antiforgery, cookies and redirects. `IMfaService` coordinates account locks, verification, recovery, invalidation and notifications in Persistence. Setup proofs retain the `IdentityApi.Mfa.Setup.v2` purpose with separate operation names. Completion rechecks expiry after waiting for the lock. An invalid replacement code rolls back the staged seed before recording the failed attempt.

The credential reauthentication window is distinct from the ten-minute recovery ticket and the fifteen-minute administrative freshness check. The 256 UTF-16 code unit input bound allows supplementary characters. Public and OAuth rate limiters share the same client IP normalization, including IPv4-mapped IPv6 and one fallback partition per policy for missing addresses. Their budgets and windows remain separate.

After acquiring account locks, session writes, administrative writes and token exchanges check the persisted token, expiration and associated authorization. Revocation of an individual token during a lock wait prevents the waiting operation. An incorrect authenticator code allows another verification attempt without displaying the setup secret again.
