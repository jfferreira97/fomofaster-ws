using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>First setup that starts by itself: Users.SetupDueAt (when) and SetupDraft (with what). Empty for everyone who is
    /// already there, so nobody is started because of this migration.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261228101500_AddUserSetupDue")]
    public partial class AddUserSetupDue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(name: "SetupDueAt", table: "Users", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "SetupDraft", table: "Users", type: "TEXT", nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "SetupDueAt", table: "Users");
            migrationBuilder.DropColumn(name: "SetupDraft", table: "Users");
        }
    }
}
