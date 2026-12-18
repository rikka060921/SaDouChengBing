using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ToDo.Context.Migrations
{
    /// <inheritdoc />
    public partial class AddPersonalDailyBodyRevision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EditSourceSummary",
                table: "daily_work_summary",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "EditedSummary",
                table: "daily_work_summary",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "HumanRevision",
                table: "daily_work_summary",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastHumanEditedAt",
                table: "daily_work_summary",
                type: "datetime(6)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EditSourceSummary",
                table: "daily_work_summary");

            migrationBuilder.DropColumn(
                name: "EditedSummary",
                table: "daily_work_summary");

            migrationBuilder.DropColumn(
                name: "HumanRevision",
                table: "daily_work_summary");

            migrationBuilder.DropColumn(
                name: "LastHumanEditedAt",
                table: "daily_work_summary");
        }
    }
}
