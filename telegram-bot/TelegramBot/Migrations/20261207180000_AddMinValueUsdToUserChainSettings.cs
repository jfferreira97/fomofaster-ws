using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>Minimum trade size in USD per chain (UserChainSetting.MinValueUsd): buys, sells and callouts under it are not sent.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261207180000_AddMinValueUsdToUserChainSettings")]
    public partial class AddMinValueUsdToUserChainSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "MinValueUsd",
                table: "UserChainSettings",
                type: "decimal(18,2)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MinValueUsd",
                table: "UserChainSettings");
        }
    }
}
