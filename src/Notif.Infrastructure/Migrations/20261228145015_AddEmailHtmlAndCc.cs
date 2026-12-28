using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Notif.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddEmailHtmlAndCc : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "CcAddresses",
                table: "email_outbox",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BodyHtml",
                table: "email_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "CcAddresses",
                table: "email_messages",
                type: "text[]",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CcAddresses",
                table: "email_outbox");

            migrationBuilder.DropColumn(
                name: "BodyHtml",
                table: "email_messages");

            migrationBuilder.DropColumn(
                name: "CcAddresses",
                table: "email_messages");
        }
    }
}
