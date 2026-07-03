using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NineKgTools.Core.DbContexts.Migrations
{
    /// <inheritdoc />
    public partial class V0_2_2_AddMediaFavoriteCreatedTime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CreatedTime",
                table: "MediaFavorite",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            // 存量收藏记录没有真实收藏时间，回填为升级时刻（本地时间），
            // 避免它们以 0001-01-01 出现在"按收藏时间排序"的最前/最后
            migrationBuilder.Sql(
                "UPDATE MediaFavorite SET CreatedTime = strftime('%Y-%m-%d %H:%M:%S', 'now', 'localtime')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CreatedTime",
                table: "MediaFavorite");
        }
    }
}
