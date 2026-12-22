using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Persistence.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261222090000_GuardSecurityAudit")]
public sealed class GuardSecurityAudit : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION guard_security_audit() RETURNS trigger LANGUAGE plpgsql SET search_path FROM CURRENT AS $audit$
        BEGIN
            IF TG_OP = 'UPDATE' AND OLD."PendingNotification" IS NOT NULL
                AND NEW."PendingNotification" IS NULL AND NEW."ProtectedRecipient" IS NULL
                AND (to_jsonb(NEW) - 'PendingNotification' - 'ProtectedRecipient') =
                    (to_jsonb(OLD) - 'PendingNotification' - 'ProtectedRecipient')
                AND EXISTS (SELECT 1 FROM "ConfirmationEmailJobs" j
                    WHERE j."Id" = OLD."Id" AND j."UserId" = OLD."UserId"
                      AND j."RelatedRequestId" = OLD."Id" AND j."Purpose" = OLD."PendingNotification"
                      AND j."ProtectedRecipient" = OLD."ProtectedRecipient") THEN
                RETURN NEW;
            END IF;
            RAISE EXCEPTION 'Security audit is append-only' USING ERRCODE = '42501';
        END $audit$;
        CREATE TRIGGER security_audit_guard BEFORE UPDATE OR DELETE ON "SecurityAuditEvents"
            FOR EACH ROW EXECUTE FUNCTION guard_security_audit();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER security_audit_guard ON "SecurityAuditEvents";
        DROP FUNCTION guard_security_audit();
        """);
}
