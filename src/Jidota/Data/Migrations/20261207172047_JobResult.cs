using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jidota.Data.Migrations
{
    /// <inheritdoc />
    public partial class JobResult : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "decision",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "decision_reason",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "diff_stat",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "rework_rounds",
                table: "jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "decision",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "decision_reason",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "diff_stat",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "rework_rounds",
                table: "jobs");
        }
    }
}
