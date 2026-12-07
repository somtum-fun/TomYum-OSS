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
            migrationBuilder.CreateIndex(
                name: "IX_user_stats_Mode_Pp",
                table: "user_stats",
                columns: new[] { "Mode", "Pp" });

            migrationBuilder.CreateIndex(
                name: "IX_scores_UserId_Mode_SubmittedAt",
                table: "scores",
                columns: new[] { "UserId", "Mode", "SubmittedAt" });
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
