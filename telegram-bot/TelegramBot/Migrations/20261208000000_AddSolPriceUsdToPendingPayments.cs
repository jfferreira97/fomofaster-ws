using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>SOL/USD price at the moment a payment was confirmed (PendingPayment.SolPriceUsd), for USD revenue on the dashboard.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261208000000_AddSolPriceUsdToPendingPayments")]
    public partial class AddSolPriceUsdToPendingPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "SolPriceUsd",
                table: "PendingPayments",
                type: "decimal(18,4)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SolPriceUsd",
                table: "PendingPayments");
        }
    }
}
