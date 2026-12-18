using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NineKgTools.Core.DbContexts.Migrations
{
    /// <summary>
    /// 别名、链接和附加信息原先用分号拼成一个字符串，内容里出现分号就会被拆坏。
    /// 这里只转换数据，不改表结构。已经是 JSON 的行保持不动，重复执行不会二次转换。
    /// </summary>
    public partial class V0_3_0_ListColumnsAsJson : Migration
    {
        private static readonly (string Table, string Column)[] Lists =
        [
            ("Medias", "AliasTitles"), ("Medias", "Links"), ("Circles", "AliasNames"), ("Creators", "AliasNames")
        ];

        // 把旧文本改写成 JSON 字符串数组：先转义 JSON 的特殊字符，再把分号换成元素分隔符。
        private static string Pieces(string table, string column) =>
            $"""('["' || replace(replace(replace(replace(replace(replace("{table}"."{column}", '\', '\\'), '"', '\"'), char(10), '\n'), char(13), '\r'), char(9), '\t'), ';', '","') || '"]')""";

        private static string Pending(string column, string type) =>
            $"""CASE WHEN json_valid("{column}") THEN json_type("{column}") <> '{type}' ELSE 1 END""";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var (table, column) in Lists)
            {
                var pieces = Pieces(table, column);
                // 含有其他控制字符的旧值无法逐项拆分，整体保留为一个元素。
                migrationBuilder.Sql($"""
                    UPDATE "{table}" SET "{column}" = CASE
                        WHEN "{column}" IS NULL OR trim("{column}") = '' THEN '[]'
                        WHEN json_valid({pieces}) THEN (
                            SELECT COALESCE(json_group_array(value), '[]')
                            FROM (SELECT value FROM json_each({pieces}) WHERE value <> '' ORDER BY key))
                        ELSE json_array("{column}") END
                    WHERE {Pending(column, "array")};
                    """);
            }

            // 旧格式为 key=value;key=value，只有第一个等号是分隔符。
            var infos = Pieces("Medias", "Infos");
            migrationBuilder.Sql($$"""
                UPDATE "Medias" SET "Infos" = CASE
                    WHEN "Infos" IS NULL OR trim("Infos") = '' THEN '{}'
                    WHEN json_valid({{infos}}) THEN (
                        SELECT COALESCE(json_group_object(
                            substr(value, 1, instr(value, '=') - 1), substr(value, instr(value, '=') + 1)), '{}')
                        FROM (SELECT value FROM json_each({{infos}}) WHERE instr(value, '=') > 0 ORDER BY key))
                    ELSE json_object('原始内容', "Infos") END
                WHERE {{Pending("Infos", "object")}};
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var (table, column) in Lists)
            {
                migrationBuilder.Sql($"""
                    UPDATE "{table}" SET "{column}" = COALESCE((
                        SELECT group_concat(value, ';')
                        FROM (SELECT value FROM json_each("{table}"."{column}") ORDER BY key)), '')
                    WHERE CASE WHEN json_valid("{column}") THEN json_type("{column}") = 'array' ELSE 0 END;
                    """);
            }

            migrationBuilder.Sql("""
                UPDATE "Medias" SET "Infos" = COALESCE((
                    SELECT group_concat(key || '=' || value, ';') FROM json_each("Medias"."Infos")), '')
                WHERE CASE WHEN json_valid("Infos") THEN json_type("Infos") = 'object' ELSE 0 END;
                """);
        }
    }
}
