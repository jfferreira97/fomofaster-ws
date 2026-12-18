using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>Trader study: Traders.Study (null, study, dismissed, passed, user) with its start, end and note.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261218050000_AddTraderStudy")]
    public partial class AddTraderStudy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "Study", table: "Traders", type: "TEXT", maxLength: 10, nullable: true);
            migrationBuilder.AddColumn<DateTime>(name: "StudyStartedAt", table: "Traders", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<DateTime>(name: "StudyEndedAt", table: "Traders", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "StudyNote", table: "Traders", type: "TEXT", maxLength: 1000, nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "Study", table: "Traders");
            migrationBuilder.DropColumn(name: "StudyStartedAt", table: "Traders");
            migrationBuilder.DropColumn(name: "StudyEndedAt", table: "Traders");
            migrationBuilder.DropColumn(name: "StudyNote", table: "Traders");
        }
    }
}
