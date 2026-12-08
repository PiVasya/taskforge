using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaskForge.Observability.Api.Migrations
{
    /// <inheritdoc />
    public partial class ClusterControlTopology : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ClusterControlAudits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Action = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    NodeId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClusterControlAudits", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ClusterControlStates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ControllerNodeId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DnsMode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    NodesJson = table.Column<string>(type: "text", nullable: false),
                    ChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ChangedBy = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClusterControlStates", x => x.Id);
                    table.CheckConstraint("CK_ClusterControlStates_Singleton", "\"Id\" = 1");
                });

            migrationBuilder.CreateTable(
                name: "ClusterNodeObservations",
                columns: table => new
                {
                    NodeId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    ConfigGeneration = table.Column<long>(type: "bigint", nullable: false),
                    Health = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    StableSince = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReportedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReportJson = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClusterNodeObservations", x => x.NodeId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ClusterControlAudits_Revision",
                table: "ClusterControlAudits",
                column: "Revision",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ClusterControlAudits");

            migrationBuilder.DropTable(
                name: "ClusterControlStates");

            migrationBuilder.DropTable(
                name: "ClusterNodeObservations");
        }
    }
}
