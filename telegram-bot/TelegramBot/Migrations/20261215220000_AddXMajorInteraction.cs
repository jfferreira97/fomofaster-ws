using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>X Major Interaction alerts (from xmajor-sidecar), each user's hidden accounts, and per-user feature flags.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261215220000_AddXMajorInteraction")]
    public partial class AddXMajorInteraction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "Features", table: "Users", type: "TEXT", nullable: true);

            migrationBuilder.CreateTable(
                name: "XMajorAlerts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false).Annotation("Sqlite:Autoincrement", true),
                    Key = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Who = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    WhoFollowers = table.Column<int>(type: "INTEGER", nullable: true),
                    Why = table.Column<string>(type: "TEXT", nullable: true),
                    How = table.Column<string>(type: "TEXT", nullable: false),
                    Type = table.Column<string>(type: "TEXT", nullable: true),
                    Act = table.Column<string>(type: "TEXT", nullable: true),
                    Verb = table.Column<string>(type: "TEXT", nullable: true),
                    Target = table.Column<string>(type: "TEXT", nullable: true),
                    Chain = table.Column<string>(type: "TEXT", nullable: false),
                    Address = table.Column<string>(type: "TEXT", nullable: false),
                    Symbol = table.Column<string>(type: "TEXT", nullable: true),
                    Name = table.Column<string>(type: "TEXT", nullable: true),
                    Mc = table.Column<double>(type: "REAL", nullable: false),
                    Liq = table.Column<double>(type: "REAL", nullable: false),
                    Link = table.Column<string>(type: "TEXT", nullable: true),
                    Text = table.Column<string>(type: "TEXT", nullable: true),
                    TweetId = table.Column<string>(type: "TEXT", nullable: true),
                    SubHandle = table.Column<string>(type: "TEXT", nullable: true),
                    SubId = table.Column<string>(type: "TEXT", nullable: true),
                    Confluence = table.Column<string>(type: "TEXT", nullable: true),
                    CardJson = table.Column<string>(type: "TEXT", nullable: true),
                    PeakMc = table.Column<double>(type: "REAL", nullable: true),
                    PeakAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    DeletedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                },
                constraints: table => { table.PrimaryKey("PK_XMajorAlerts", x => x.Id); });
            migrationBuilder.CreateIndex(name: "IX_XMajorAlerts_Key", table: "XMajorAlerts", column: "Key", unique: true);
            migrationBuilder.CreateIndex(name: "IX_XMajorAlerts_At", table: "XMajorAlerts", column: "At");

            migrationBuilder.CreateTable(
                name: "XMajorDismissals",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false).Annotation("Sqlite:Autoincrement", true),
                    UserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Handle = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false),
                },
                constraints: table => { table.PrimaryKey("PK_XMajorDismissals", x => x.Id); });
            migrationBuilder.CreateIndex(name: "IX_XMajorDismissals_UserId_Handle", table: "XMajorDismissals", columns: new[] { "UserId", "Handle" }, unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "XMajorDismissals");
            migrationBuilder.DropTable(name: "XMajorAlerts");
            migrationBuilder.DropColumn(name: "Features", table: "Users");
        }
    }
}
