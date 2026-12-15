using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>X Major Interaction: the alert's check lines (the green and red marks), shown folded under each alert on the feed.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261215230000_AddXMajorChecks")]
    public partial class AddXMajorChecks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "Checks", table: "XMajorAlerts", type: "TEXT", nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "Checks", table: "XMajorAlerts");
        }
    }
}
