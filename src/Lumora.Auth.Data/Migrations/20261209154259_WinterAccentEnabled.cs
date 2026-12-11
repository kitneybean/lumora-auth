using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lumora.Auth.Data.Migrations
{
    /// <inheritdoc />
    public partial class WinterAccentEnabled : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "WinterAccentEnabled",
                table: "SiteSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WinterAccentEnabled",
                table: "SiteSettings");
        }
    }
}
