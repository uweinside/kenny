using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class KeepDailySpendingFloorAcrossReset : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "daily_spend_floor_date",
                table: "accounts",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "daily_spend_floor_micro_usd",
                table: "accounts",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "daily_spend_floor_date",
                table: "accounts");

            migrationBuilder.DropColumn(
                name: "daily_spend_floor_micro_usd",
                table: "accounts");
        }
    }
}
