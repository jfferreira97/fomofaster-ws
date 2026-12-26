using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>Perps alerts: the positions' changes, the per-user switches and size, and the event behind an alert.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261226150000_AddPerps")]
    public partial class AddPerps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(name: "NotifyPerps", table: "Users", type: "INTEGER", nullable: false, defaultValue: true);
            migrationBuilder.AddColumn<bool>(name: "NotifyPerpTrending", table: "Users", type: "INTEGER", nullable: false, defaultValue: true);
            migrationBuilder.AddColumn<decimal>(name: "PerpMinUsd", table: "Users", type: "TEXT", nullable: false, defaultValue: 1000m);
            migrationBuilder.AddColumn<int>(name: "PerpEventId", table: "Notifications", type: "INTEGER", nullable: true);

            migrationBuilder.CreateTable(
                name: "PerpEvents",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Alerted = table.Column<bool>(type: "INTEGER", nullable: false),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ChangeUsd = table.Column<double>(type: "REAL", nullable: false),
                    Coin = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    IsBuy = table.Column<bool>(type: "INTEGER", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 12, nullable: false),
                    Leverage = table.Column<decimal>(type: "TEXT", nullable: true),
                    OpenedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    OrderKey = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    OrderPnl = table.Column<double>(type: "REAL", nullable: false),
                    OrderSize = table.Column<double>(type: "REAL", nullable: false),
                    PeakUsd = table.Column<double>(type: "REAL", nullable: false),
                    Platform = table.Column<string>(type: "TEXT", nullable: false),
                    PnlPct = table.Column<double>(type: "REAL", nullable: true),
                    PnlUsd = table.Column<double>(type: "REAL", nullable: true),
                    PositionUsd = table.Column<double>(type: "REAL", nullable: false),
                    Price = table.Column<double>(type: "REAL", nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Side = table.Column<string>(type: "TEXT", maxLength: 5, nullable: false),
                    Size = table.Column<double>(type: "REAL", nullable: false),
                    ToldAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ToldSize = table.Column<double>(type: "REAL", nullable: false),
                    Trader = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    TraderCount = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table => table.PrimaryKey("PK_PerpEvents", x => x.Id));

            migrationBuilder.CreateIndex(name: "IX_PerpEvents_At", table: "PerpEvents", column: "At");
            migrationBuilder.CreateIndex(name: "IX_PerpEvents_OrderKey", table: "PerpEvents", column: "OrderKey");
            migrationBuilder.CreateIndex(name: "IX_PerpEvents_Platform_Trader_Coin", table: "PerpEvents", columns: new[] { "Platform", "Trader", "Coin" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "PerpEvents");
            migrationBuilder.DropColumn(name: "PerpEventId", table: "Notifications");
            migrationBuilder.DropColumn(name: "NotifyPerps", table: "Users");
            migrationBuilder.DropColumn(name: "NotifyPerpTrending", table: "Users");
            migrationBuilder.DropColumn(name: "PerpMinUsd", table: "Users");
        }
    }
}
