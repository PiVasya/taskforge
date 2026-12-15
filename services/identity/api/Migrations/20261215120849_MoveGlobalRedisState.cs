using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaskForge.Identity.Api.Migrations
{
    /// <inheritdoc />
    public partial class MoveGlobalRedisState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IdentityRateWindows",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Count = table.Column<int>(type: "integer", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdentityRateWindows", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "IdentityRecoveryRecords",
                columns: table => new
                {
                    UserKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Key = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdentityRecoveryRecords", x => x.UserKey);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IdentityRateWindows_ExpiresAt",
                table: "IdentityRateWindows",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_IdentityRecoveryRecords_ExpiresAt",
                table: "IdentityRecoveryRecords",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_IdentityRecoveryRecords_Key",
                table: "IdentityRecoveryRecords",
                column: "Key",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "IdentityRateWindows");

            migrationBuilder.DropTable(
                name: "IdentityRecoveryRecords");
        }
    }
}
