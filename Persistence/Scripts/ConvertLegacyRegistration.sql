-- Optional, manual psql step after PendingRegistrationExpiry, with old writers offline.
-- Supply reviewed_user_id, reviewed_concurrency_stamp and lifetime_days via psql -v.
-- Review provenance and back up first. This irreversibly removes the old password hash.
-- Run inside a transaction and verify UPDATE 1 before committing.
UPDATE "AspNetUsers" AS u
SET "PasswordHash" = NULL,
    "SecurityStamp" = gen_random_uuid()::text,
    "ConcurrencyStamp" = gen_random_uuid()::text,
    "RegistrationExpiresAtUtc" = CURRENT_TIMESTAMP + make_interval(days => :'lifetime_days'::integer)
WHERE u."Id" = :'reviewed_user_id'::uuid
  AND u."ConcurrencyStamp" = :'reviewed_concurrency_stamp'
  AND :'lifetime_days'::integer BETWEEN 1 AND 365
  AND u."RegistrationExpiresAtUtc" IS NULL
  AND NOT u."EmailConfirmed"
  AND u."PasswordHash" IS NOT NULL
  AND u."Email" = u."UserName"
  AND u."NormalizedEmail" = u."NormalizedUserName"
  AND u."PhoneNumber" IS NULL
  AND NOT u."TwoFactorEnabled"
  AND NOT EXISTS (SELECT 1 FROM "AspNetUserRoles" WHERE "UserId" = u."Id")
  AND NOT EXISTS (SELECT 1 FROM "AspNetUserClaims" WHERE "UserId" = u."Id")
  AND NOT EXISTS (SELECT 1 FROM "AspNetUserLogins" WHERE "UserId" = u."Id")
  AND NOT EXISTS (SELECT 1 FROM "AspNetUserTokens" WHERE "UserId" = u."Id");
