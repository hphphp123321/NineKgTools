using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NineKgTools.Core.DbContexts.Migrations
{
    /// <inheritdoc />
    public partial class V0_3_0_SourceFileIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EntryFileKey",
                table: "MediaSources",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FileKey",
                table: "MediaSources",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EntryFileKey",
                table: "MediaSources");

            migrationBuilder.DropColumn(
                name: "FileKey",
                table: "MediaSources");
        }
    }
}
