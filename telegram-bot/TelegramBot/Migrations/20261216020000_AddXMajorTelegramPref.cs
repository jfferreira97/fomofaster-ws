using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>X Major Interaction alerts in Telegram: a per-user on/off, on by default.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261216020000_AddXMajorTelegramPref")]
    public partial class AddXMajorTelegramPref : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(name: "NotifyXMajor", table: "Users", type: "INTEGER", nullable: false, defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "NotifyXMajor", table: "Users");
        }
    }
}
