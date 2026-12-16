using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>First setup: Users.SetupState (0 done, 1 pending with alerts on, 2 pending with nothing sent). Everyone who
    /// is neither paying nor on a running trial starts pending (1), so the site and the bot offer them the choice.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261216213000_AddUserSetupState")]
    public partial class AddUserSetupState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(name: "SetupState", table: "Users", type: "INTEGER", nullable: false, defaultValue: 0);
            migrationBuilder.Sql(@"UPDATE Users SET SetupState = 1
                WHERE IsRN4L = 0 AND NOT (IsRegisteredNurse = 1 AND RNExpiresAt > datetime('now'))
                  AND NOT (TrialExpiresAt IS NOT NULL AND TrialExpiresAt > datetime('now'))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "SetupState", table: "Users");
        }
    }
}
