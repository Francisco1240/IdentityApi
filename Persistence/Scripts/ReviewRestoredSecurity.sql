-- Run with a read-only role in the isolated restored database. Compare with
-- independently retained evidence before allowing traffic or worker activity.
SELECT
    (SELECT count(*) FROM "AspNetUserRoles" m JOIN "AspNetUsers" u ON u."Id" = m."UserId"
        WHERE m."RoleId" = 'ca1792eb-8324-46b8-870e-94677814fb5f' AND u."TwoFactorEnabled"
          AND u."EmailConfirmed" AND u."PasswordHash" IS NOT NULL AND u."SuspendedAtUtc" IS NULL
          AND (NOT u."LockoutEnabled" OR u."LockoutEnd" IS NULL OR u."LockoutEnd" <= now())) AS eligible_roots,
    (SELECT count(*) FROM "AspNetUsers" WHERE "SuspendedAtUtc" IS NOT NULL) AS suspended,
    (SELECT count(*) FROM "UserSessions" WHERE "RevokedAtUtc" IS NULL AND "ExpiresAtUtc" > now()) AS live_sessions,
    (SELECT count(*) FROM "OpenIddictAuthorizations" WHERE "Status" = 'valid') AS valid_grants,
    (SELECT count(*) FROM "OpenIddictTokens" WHERE "Status" = 'valid') AS valid_tokens,
    (SELECT count(*) FROM "PendingEmailChanges") AS address_changes,
    (SELECT count(*) FROM "SecurityAuditEvents" WHERE "PendingNotification" IS NOT NULL) AS outstanding_notices,
    (SELECT max("OccurredAtUtc") FROM "SecurityAuditEvents") AS latest_audit,
    (SELECT count(*) FROM "ConfirmationEmailJobs" WHERE "Status" IN (0, 1)) AS active_jobs,
    (SELECT count(*) FROM "ConfirmationEmailAttempts" WHERE "Outcome" IS NULL) AS unresolved_attempts;
