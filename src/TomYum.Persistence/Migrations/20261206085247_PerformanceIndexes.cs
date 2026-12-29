using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TomYum.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PerformanceIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // An EnsureCreated database, or a retry after a partial MySQL DDL commit,
            // may already contain either index. A conflicting definition must still fail.
            EnsureIndex(migrationBuilder, "user_stats", "Mode,Pp");
            EnsureIndex(migrationBuilder, "scores", "UserId,Mode,SubmittedAt");
        }

        private static void EnsureIndex(MigrationBuilder migrationBuilder, string table, string columns)
        {
            var name = $"IX_{table}_{columns.Replace(',', '_')}";
            migrationBuilder.Sql($"""
                SET @index_sql = IF(EXISTS (
                    SELECT 1 FROM information_schema.statistics
                    WHERE table_schema = DATABASE() AND table_name = '{table}' AND index_name = '{name}'
                    GROUP BY index_name
                    HAVING GROUP_CONCAT(column_name ORDER BY seq_in_index) = '{columns}'
                       AND MIN(non_unique) = 1 AND COUNT(sub_part) = 0
                       AND MIN(collation) = 'A' AND MAX(collation) = 'A'
                ), 'SELECT 1', 'CREATE INDEX `{name}` ON `{table}` ({columns})');
                PREPARE index_statement FROM @index_sql;
                EXECUTE index_statement;
                DEALLOCATE PREPARE index_statement;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_user_stats_Mode_Pp",
                table: "user_stats");

            migrationBuilder.DropIndex(
                name: "IX_scores_UserId_Mode_SubmittedAt",
                table: "scores");
        }
    }
}
