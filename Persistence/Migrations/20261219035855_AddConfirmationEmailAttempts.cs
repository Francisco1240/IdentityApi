using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddConfirmationEmailAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ConfirmationEmailJobs_CreatedAtUtc_Id",
                table: "ConfirmationEmailJobs");

            migrationBuilder.AddColumn<short>(
                name: "AttemptCount",
                table: "ConfirmationEmailJobs",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextAttemptAtUtc",
                table: "ConfirmationEmailJobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "ConfirmationEmailJobs" SET "NextAttemptAtUtc" = "CreatedAtUtc";
                """);

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "NextAttemptAtUtc",
                table: "ConfirmationEmailJobs",
                type: "timestamp with time zone",
                nullable: false,
                oldClrType: typeof(DateTimeOffset),
                oldType: "timestamp with time zone",
                oldNullable: true);

            migrationBuilder.CreateTable(
                name: "ConfirmationEmailAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecipientKey = table.Column<byte[]>(type: "bytea", nullable: false),
                    StartedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Outcome = table.Column<short>(type: "smallint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConfirmationEmailAttempts", x => x.Id);
                    table.CheckConstraint("CK_ConfirmationEmailAttempts_Completion", "(\"Outcome\" IS NULL) = (\"CompletedAtUtc\" IS NULL)\nAND (\"CompletedAtUtc\" IS NULL OR \"CompletedAtUtc\" >= \"StartedAtUtc\")");
                    table.CheckConstraint("CK_ConfirmationEmailAttempts_Outcome", "\"Outcome\" IN (0, 1, 3, 4, 5, 6)");
                    table.CheckConstraint("CK_ConfirmationEmailAttempts_RecipientKey", "octet_length(\"RecipientKey\") = 32");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmationEmailJobs_CompletedAtUtc",
                table: "ConfirmationEmailJobs",
                column: "CompletedAtUtc",
                filter: "\"CompletedAtUtc\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmationEmailJobs_Pending",
                table: "ConfirmationEmailJobs",
                columns: new[] { "NextAttemptAtUtc", "CreatedAtUtc", "Id" },
                filter: "\"Status\" = 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ConfirmationEmailJobs_AttemptCount",
                table: "ConfirmationEmailJobs",
                sql: "\"AttemptCount\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ConfirmationEmailJobs_NextAttempt",
                table: "ConfirmationEmailJobs",
                sql: "\"NextAttemptAtUtc\" >= \"CreatedAtUtc\"");

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmationEmailAttempts_JobId_StartedAtUtc",
                table: "ConfirmationEmailAttempts",
                columns: new[] { "JobId", "StartedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmationEmailAttempts_RecipientKey_StartedAtUtc",
                table: "ConfirmationEmailAttempts",
                columns: new[] { "RecipientKey", "StartedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmationEmailAttempts_StartedAtUtc",
                table: "ConfirmationEmailAttempts",
                column: "StartedAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ConfirmationEmailAttempts");

            migrationBuilder.DropIndex(
                name: "IX_ConfirmationEmailJobs_CompletedAtUtc",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropIndex(
                name: "IX_ConfirmationEmailJobs_Pending",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ConfirmationEmailJobs_AttemptCount",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ConfirmationEmailJobs_NextAttempt",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropColumn(
                name: "AttemptCount",
                table: "ConfirmationEmailJobs");

            migrationBuilder.DropColumn(
                name: "NextAttemptAtUtc",
                table: "ConfirmationEmailJobs");

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmationEmailJobs_CreatedAtUtc_Id",
                table: "ConfirmationEmailJobs",
                columns: new[] { "CreatedAtUtc", "Id" },
                filter: "\"Status\" = 0");
        }
    }
}
