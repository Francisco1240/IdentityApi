using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AccountLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Pre-upgrade user grants have no durable session. Require fresh interactive
            // authentication at the coordinated cutover, preserving machine credentials.
            migrationBuilder.Sql("""
                UPDATE "OpenIddictTokens" SET "Status" = 'revoked'
                WHERE "Status" = 'valid' AND "Subject" IS NOT NULL AND "Subject" NOT LIKE 'client:%';
                UPDATE "OpenIddictAuthorizations" SET "Status" = 'revoked'
                WHERE "Status" = 'valid' AND "Subject" IS NOT NULL AND "Subject" NOT LIKE 'client:%';
                """);

            migrationBuilder.DropIndex(
                name: "UX_ConfirmationEmailJobs_ActiveUser",
                table: "ConfirmationEmailJobs");

            migrationBuilder.AddColumn<short>(
                name: "PendingNotification",
                table: "SecurityAuditEvents",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedRecipient",
                table: "SecurityAuditEvents",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "CredentialVersion",
                table: "ConfirmationEmailJobs",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedRecipient",
                table: "ConfirmationEmailJobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "Purpose",
                table: "ConfirmationEmailJobs",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<Guid>(
                name: "RelatedRequestId",
                table: "ConfirmationEmailJobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "Purpose",
                table: "ConfirmationEmailAttempts",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SuspendedAtUtc",
                table: "AspNetUsers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PendingEmailChanges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProtectedEmail = table.Column<string>(type: "text", nullable: false),
                    CredentialVersion = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RequiresCurrentEmailConfirmation = table.Column<bool>(type: "boolean", nullable: false),
                    CurrentEmailConfirmedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NewEmailConfirmedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PendingEmailChanges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PendingEmailChanges_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "UserSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthenticatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AuthenticationMethod = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevocationReason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserSessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_UserSessions_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SecurityAuditEvents_OccurredAtUtc_Id",
                table: "SecurityAuditEvents",
                columns: new[] { "OccurredAtUtc", "Id" },
                filter: "\"PendingNotification\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SecurityAuditEvents_UserId_Action_OccurredAtUtc",
                table: "SecurityAuditEvents",
                columns: new[] { "UserId", "Action", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmationEmailJobs_RelatedRequestId_Purpose",
                table: "ConfirmationEmailJobs",
                columns: new[] { "RelatedRequestId", "Purpose" },
                unique: true,
                filter: "\"RelatedRequestId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_ConfirmationEmailJobs_ActiveUser",
                table: "ConfirmationEmailJobs",
                columns: new[] { "UserId", "Purpose" },
                unique: true,
                filter: "\"Status\" IN (0, 1) AND \"Purpose\" IN (0, 1)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ConfirmationEmailJobs_Purpose",
                table: "ConfirmationEmailJobs",
                sql: "\"Purpose\" BETWEEN 0 AND 10\nAND ((\"Purpose\" BETWEEN 1 AND 3) = (\"CredentialVersion\" IS NOT NULL))\nAND (\"CredentialVersion\" IS NULL OR octet_length(\"CredentialVersion\") = 32)\nAND ((\"Purpose\" >= 2) = (\"RelatedRequestId\" IS NOT NULL))\nAND ((\"Purpose\" >= 4) = (\"ProtectedRecipient\" IS NOT NULL))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ConfirmationEmailAttempts_Purpose",
                table: "ConfirmationEmailAttempts",
                sql: "\"Purpose\" BETWEEN 0 AND 10");

            migrationBuilder.CreateIndex(
                name: "IX_PendingEmailChanges_ExpiresAtUtc",
                table: "PendingEmailChanges",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_PendingEmailChanges_UserId",
                table: "PendingEmailChanges",
                column: "UserId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_UserSessions_ExpiresAtUtc",
                table: "UserSessions",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_UserSessions_UserId_RevokedAtUtc",
                table: "UserSessions",
                columns: new[] { "UserId", "RevokedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Old workers cannot distinguish security messages from activation jobs.
            migrationBuilder.Sql("""
                DO $guard$ BEGIN
                    IF EXISTS (SELECT FROM "ConfirmationEmailJobs" WHERE "Purpose" <> 0)
                       OR EXISTS (SELECT FROM "SecurityAuditEvents" WHERE "PendingNotification" IS NOT NULL)
                       OR EXISTS (SELECT FROM "AspNetUsers" WHERE "SuspendedAtUtc" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Account lifecycle data requires coordinated recovery';
                    END IF;
                END $guard$;
                """);
            migrationBuilder.DropTable(
                name: "PendingEmailChanges");

            migrationBuilder.DropTable(
                name: "UserSessions");

            migrationBuilder.DropIndex(
                name: "IX_SecurityAuditEvents_OccurredAtUtc_Id",
                table: "SecurityAuditEvents");

            migrationBuilder.DropIndex(
                name: "IX_SecurityAuditEvents_UserId_Action_OccurredAtUtc",
                table: "SecurityAuditEvents");

            migrationBuilder.DropIndex(
                name: "IX_ConfirmationEmailJobs_RelatedRequestId_Purpose",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropIndex(
                name: "UX_ConfirmationEmailJobs_ActiveUser",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ConfirmationEmailJobs_Purpose",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ConfirmationEmailAttempts_Purpose",
                table: "ConfirmationEmailAttempts");

            migrationBuilder.DropColumn(
                name: "PendingNotification",
                table: "SecurityAuditEvents");

            migrationBuilder.DropColumn(
                name: "ProtectedRecipient",
                table: "SecurityAuditEvents");

            migrationBuilder.DropColumn(
                name: "CredentialVersion",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropColumn(
                name: "ProtectedRecipient",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropColumn(
                name: "Purpose",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropColumn(
                name: "RelatedRequestId",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropColumn(
                name: "Purpose",
                table: "ConfirmationEmailAttempts");

            migrationBuilder.DropColumn(
                name: "SuspendedAtUtc",
                table: "AspNetUsers");

            migrationBuilder.CreateIndex(
                name: "UX_ConfirmationEmailJobs_ActiveUser",
                table: "ConfirmationEmailJobs",
                column: "UserId",
                unique: true,
                filter: "\"Status\" IN (0, 1)");
        }
    }
}
