using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lumora.Auth.Data.Migrations
{
    /// <inheritdoc />
    public partial class BackfillLegacyTestServerLease : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The original lease migration may already be recorded on existing installations.
            // Keep this idempotent data repair in its own migration so those installations receive it.
            migrationBuilder.Sql("""
                UPDATE "Servers"
                SET "TestExpiresAt" = CURRENT_TIMESTAMP + INTERVAL '14 days'
                WHERE "IsTestInstance" = TRUE AND "TestExpiresAt" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Deliberately keep assigned expiries on rollback; clearing them would renew test servers indefinitely.
        }
    }
}
