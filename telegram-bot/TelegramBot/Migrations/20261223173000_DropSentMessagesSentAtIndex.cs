using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramBot.Data;

#nullable disable

namespace TelegramBot.Migrations
{
    /// <summary>No query searches SentMessages by SentAt (old ones leave with their Notification), and every message sent had to write to this index.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261223173000_DropSentMessagesSentAtIndex")]
    public partial class DropSentMessagesSentAtIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.DropIndex(name: "IX_SentMessages_SentAt", table: "SentMessages");

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.CreateIndex(name: "IX_SentMessages_SentAt", table: "SentMessages", column: "SentAt");
    }
}
