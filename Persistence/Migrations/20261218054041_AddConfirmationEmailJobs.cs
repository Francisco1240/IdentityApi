using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddConfirmationEmailJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ConfirmationEmailJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    RegistrationExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<short>(type: "smallint", nullable: false),
                    CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConfirmationEmailJobs", x => x.Id);
                    table.CheckConstraint("CK_ConfirmationEmailJobs_Completion", "(\"Status\" IN (0, 1)) = (\"CompletedAtUtc\" IS NULL)");
                    table.CheckConstraint("CK_ConfirmationEmailJobs_Expiry", "\"RegistrationExpiresAtUtc\" > \"CreatedAtUtc\"");
                    table.CheckConstraint("CK_ConfirmationEmailJobs_Status", "\"Status\" IN (0, 1, 2, 3, 4)");
                    table.ForeignKey(
                        name: "FK_ConfirmationEmailJobs_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmationEmailJobs_CreatedAtUtc_Id",
                table: "ConfirmationEmailJobs",
                columns: new[] { "CreatedAtUtc", "Id" },
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmationEmailJobs_UserId_CreatedAtUtc",
                table: "ConfirmationEmailJobs",
                columns: new[] { "UserId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "UX_ConfirmationEmailJobs_ActiveUser",
                table: "ConfirmationEmailJobs",
                column: "UserId",
                unique: true,
                filter: "\"Status\" IN (0, 1)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ConfirmationEmailJobs");
        }
    }
}
