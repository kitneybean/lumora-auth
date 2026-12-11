using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lumora.Auth.Data.Migrations
{
    /// <inheritdoc />
    public partial class TestRunHistoryAndPublishGate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RequirePassedTestBeforePublish",
                table: "Builds",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "BuildTestRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameBuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    TestServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    DraftRevision = table.Column<int>(type: "integer", nullable: false),
                    Passed = table.Column<bool>(type: "boolean", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Details = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BuildTestRuns", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BuildTestRuns_GameBuildId_DraftRevision_Passed",
                table: "BuildTestRuns",
                columns: new[] { "GameBuildId", "DraftRevision", "Passed" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BuildTestRuns");

            migrationBuilder.DropColumn(
                name: "RequirePassedTestBeforePublish",
                table: "Builds");
        }
    }
}
