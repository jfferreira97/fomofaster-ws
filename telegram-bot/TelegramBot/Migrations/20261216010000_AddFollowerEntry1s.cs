using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>Call outcomes: follower entry measured on 1-second bars 1.5 s after the call, plus the replay from the trader's own price; EntryCaptures holds the live price paths that entry is measured on.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261216010000_AddFollowerEntry1s")]
    public partial class AddFollowerEntry1s : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "EntryMode", table: "CallOutcomes", type: "TEXT", maxLength: 4, nullable: true);
            migrationBuilder.AddColumn<double>(name: "PriceAtCall", table: "CallOutcomes", type: "REAL", nullable: true);
            migrationBuilder.AddColumn<double>(name: "FollowGap", table: "CallOutcomes", type: "REAL", nullable: true);
            migrationBuilder.AddColumn<double>(name: "EvScalpAtCall", table: "CallOutcomes", type: "REAL", nullable: true);
            migrationBuilder.AddColumn<double>(name: "EvFlipAtCall", table: "CallOutcomes", type: "REAL", nullable: true);
            migrationBuilder.AddColumn<double>(name: "EvRunnerAtCall", table: "CallOutcomes", type: "REAL", nullable: true);
            migrationBuilder.AddColumn<double>(name: "EvQuickAtCall", table: "CallOutcomes", type: "REAL", nullable: true);
            migrationBuilder.AddColumn<double>(name: "Pk1hAtCall", table: "CallOutcomes", type: "REAL", nullable: true);

            migrationBuilder.CreateTable(
                name: "EntryCaptures",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false).Annotation("Sqlite:Autoincrement", true),
                    Mint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    NetworkId = table.Column<int>(type: "INTEGER", nullable: false),
                    CallMs = table.Column<long>(type: "INTEGER", nullable: false),
                    Key = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    PathJson = table.Column<string>(type: "TEXT", nullable: false),
                    CapturedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                },
                constraints: table => { table.PrimaryKey("PK_EntryCaptures", x => x.Id); });
            migrationBuilder.CreateIndex(name: "IX_EntryCaptures_Mint_CallMs", table: "EntryCaptures", columns: new[] { "Mint", "CallMs" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "EntryCaptures");
            migrationBuilder.DropColumn(name: "EntryMode", table: "CallOutcomes");
            migrationBuilder.DropColumn(name: "PriceAtCall", table: "CallOutcomes");
            migrationBuilder.DropColumn(name: "FollowGap", table: "CallOutcomes");
            migrationBuilder.DropColumn(name: "EvScalpAtCall", table: "CallOutcomes");
            migrationBuilder.DropColumn(name: "EvFlipAtCall", table: "CallOutcomes");
            migrationBuilder.DropColumn(name: "EvRunnerAtCall", table: "CallOutcomes");
            migrationBuilder.DropColumn(name: "EvQuickAtCall", table: "CallOutcomes");
            migrationBuilder.DropColumn(name: "Pk1hAtCall", table: "CallOutcomes");
        }
    }
}
