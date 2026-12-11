using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lumora.Auth.Data.Migrations
{
    /// <inheritdoc />
    public partial class PublishedBuildRevisionHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BuildRevisions",
                columns: table => new
                {
                    GameBuildId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    ClientManifestJson = table.Column<string>(type: "jsonb", nullable: false),
                    ServerManifestJson = table.Column<string>(type: "jsonb", nullable: false),
                    PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    PublishedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    IsRollback = table.Column<bool>(type: "boolean", nullable: false),
                    RolledBackFromRevision = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BuildRevisions", x => new { x.GameBuildId, x.Revision });
                    table.ForeignKey(
                        name: "FK_BuildRevisions_Builds_GameBuildId",
                        column: x => x.GameBuildId,
                        principalTable: "Builds",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Preserve the currently published snapshot as the first rollback point for existing builds.
            migrationBuilder.Sql("""
                INSERT INTO "BuildRevisions" ("GameBuildId", "Revision", "ClientManifestJson", "ServerManifestJson", "PublishedAt", "PublishedBy", "IsRollback", "RolledBackFromRevision")
                SELECT "Id", "Revision", "PublishedManifestJson"::jsonb, "PublishedServerManifestJson"::jsonb, "PublishedAt", NULL, FALSE, NULL
                FROM "Builds"
                WHERE "IsPublished" = TRUE AND "PublishedAt" IS NOT NULL
                  AND "PublishedManifestJson" IS NOT NULL AND "PublishedServerManifestJson" IS NOT NULL
                ON CONFLICT ("GameBuildId", "Revision") DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BuildRevisions");
        }
    }
}
