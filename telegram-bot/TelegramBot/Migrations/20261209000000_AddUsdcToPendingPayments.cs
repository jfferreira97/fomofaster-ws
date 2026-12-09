using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>USDC payments: the USDC amount an address accepts, what actually paid it, and when/how it was swept to the treasury.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261209000000_AddUsdcToPendingPayments")]
    public partial class AddUsdcToPendingPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(name: "AmountUsdc", table: "PendingPayments", type: "decimal(18,2)", nullable: true);
            migrationBuilder.AddColumn<string>(name: "PaidCurrency", table: "PendingPayments", type: "TEXT", maxLength: 10, nullable: true);
            migrationBuilder.AddColumn<decimal>(name: "PaidAmount", table: "PendingPayments", type: "decimal(28,9)", nullable: true);
            migrationBuilder.AddColumn<DateTime>(name: "SweptAt", table: "PendingPayments", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "SweepSignature", table: "PendingPayments", type: "TEXT", maxLength: 120, nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "AmountUsdc", table: "PendingPayments");
            migrationBuilder.DropColumn(name: "PaidCurrency", table: "PendingPayments");
            migrationBuilder.DropColumn(name: "PaidAmount", table: "PendingPayments");
            migrationBuilder.DropColumn(name: "SweptAt", table: "PendingPayments");
            migrationBuilder.DropColumn(name: "SweepSignature", table: "PendingPayments");
        }
    }
}
