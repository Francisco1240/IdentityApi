using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddConfirmationEmailJobReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FailureCode",
                table: "ConfirmationEmailJobs",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LockId",
                table: "ConfirmationEmailJobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LockedUntilUtc",
                table: "ConfirmationEmailJobs",
                type: "timestamp with time zone",
                nullable: true);

            // Legacy processing rows have no recoverable owner. Upgrade with consumers stopped.
            migrationBuilder.Sql("""UPDATE "ConfirmationEmailJobs" SET "Status" = 0 WHERE "Status" = 1;""");

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmationEmailJobs_LockedUntilUtc_Id",
                table: "ConfirmationEmailJobs",
                columns: new[] { "LockedUntilUtc", "Id" },
                filter: "\"Status\" = 1");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ConfirmationEmailJobs_Failure",
                table: "ConfirmationEmailJobs",
                sql: "\"FailureCode\" IS NULL OR (\"Status\" = 3 AND \"FailureCode\" IN\n('ConnectionFailed','AuthenticationFailed','TransientFailure','PermanentFailure','DeliveryUnknown'))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ConfirmationEmailJobs_Reservation",
                table: "ConfirmationEmailJobs",
                sql: "(\"Status\" = 1 AND \"LockId\" IS NOT NULL AND \"LockedUntilUtc\" IS NOT NULL)\nOR (\"Status\" <> 1 AND \"LockId\" IS NULL AND \"LockedUntilUtc\" IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ConfirmationEmailJobs_LockedUntilUtc_Id",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ConfirmationEmailJobs_Failure",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ConfirmationEmailJobs_Reservation",
                table: "ConfirmationEmailJobs");

            migrationBuilder.Sql("""UPDATE "ConfirmationEmailJobs" SET "Status" = 0 WHERE "Status" = 1;""");

            migrationBuilder.DropColumn(
                name: "FailureCode",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropColumn(
                name: "LockId",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropColumn(
                name: "LockedUntilUtc",
                table: "ConfirmationEmailJobs");
        }
    }
}
