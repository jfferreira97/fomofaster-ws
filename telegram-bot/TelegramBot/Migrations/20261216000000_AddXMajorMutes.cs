using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>X Major Interaction: a mute can be an account, a token, or one token from one account (existing rows are account mutes).</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261216000000_AddXMajorMutes")]
    public partial class AddXMajorMutes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "Kind", table: "XMajorDismissals", type: "TEXT", maxLength: 10, nullable: false, defaultValue: "account");
            migrationBuilder.AddColumn<string>(name: "Address", table: "XMajorDismissals", type: "TEXT", maxLength: 100, nullable: false, defaultValue: "");
            migrationBuilder.DropIndex(name: "IX_XMajorDismissals_UserId_Handle", table: "XMajorDismissals");
            migrationBuilder.CreateIndex(name: "IX_XMajorDismissals_UserId_Kind_Handle_Address", table: "XMajorDismissals", columns: new[] { "UserId", "Kind", "Handle", "Address" }, unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(name: "IX_XMajorDismissals_UserId_Kind_Handle_Address", table: "XMajorDismissals");
            migrationBuilder.Sql("DELETE FROM XMajorDismissals WHERE Kind <> 'account'");
            migrationBuilder.DropColumn(name: "Kind", table: "XMajorDismissals");
            migrationBuilder.DropColumn(name: "Address", table: "XMajorDismissals");
            migrationBuilder.CreateIndex(name: "IX_XMajorDismissals_UserId_Handle", table: "XMajorDismissals", columns: new[] { "UserId", "Handle" }, unique: true);
        }
    }
}
