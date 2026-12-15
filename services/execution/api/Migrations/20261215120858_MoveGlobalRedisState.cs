using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaskForge.Execution.Api.Migrations
{
    /// <inheritdoc />
    public partial class MoveGlobalRedisState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ExecutionInteractiveReservations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: false),
                    TicketHash = table.Column<string>(type: "text", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExecutionInteractiveReservations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExecutionVerdictLeases",
                columns: table => new
                {
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    Owner = table.Column<string>(type: "text", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExecutionVerdictLeases", x => x.JobId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionInteractiveReservations_ExpiresAt",
                table: "ExecutionInteractiveReservations",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionInteractiveReservations_UserId_ExpiresAt",
                table: "ExecutionInteractiveReservations",
                columns: new[] { "UserId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionVerdictLeases_ExpiresAt",
                table: "ExecutionVerdictLeases",
                column: "ExpiresAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ExecutionInteractiveReservations");

            migrationBuilder.DropTable(
                name: "ExecutionVerdictLeases");
        }
    }
}
