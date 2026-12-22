using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NineKgTools.Core.DbContexts.Migrations
{
    /// <inheritdoc />
    public partial class V0_3_0_SiteFailures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SiteFailures",
                table: "MediaSources",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SiteFailures",
                table: "MediaSources");
        }
    }
}
