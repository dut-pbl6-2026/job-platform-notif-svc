using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Notif.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddEmailThreadingAndParticipants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_email_threads_application_id",
                table: "email_threads");

            migrationBuilder.AddColumn<Guid>(
                name: "CompanyId",
                table: "email_threads",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "BodyRedactedAtUtc",
                table: "email_outbox",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InReplyTo",
                table: "email_outbox",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MessageId",
                table: "email_outbox",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "References",
                table: "email_outbox",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReplyTo",
                table: "email_outbox",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ThreadId",
                table: "email_outbox",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IdempotencyKey",
                table: "email_messages",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "ToAddresses",
                table: "email_messages",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.CreateTable(
                name: "email_thread_participants",
                columns: table => new
                {
                    ThreadId = table.Column<Guid>(type: "uuid", nullable: false),
                    Address = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_email_thread_participants", x => new { x.ThreadId, x.Address });
                    table.ForeignKey(
                        name: "FK_email_thread_participants_email_threads_ThreadId",
                        column: x => x.ThreadId,
                        principalTable: "email_threads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_email_threads_application_id",
                table: "email_threads",
                column: "ApplicationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_email_outbox_redaction",
                table: "email_outbox",
                columns: new[] { "BodyRedactedAtUtc", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_email_messages_thread_idempotency_unique",
                table: "email_messages",
                columns: new[] { "ThreadId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_email_thread_participants_address",
                table: "email_thread_participants",
                column: "Address");

            migrationBuilder.Sql(
                """
                UPDATE email_messages
                SET "ToAddresses" = regexp_split_to_array(btrim("ToAddress"), '\s*,\s*'),
                    "ToAddress" = btrim(split_part("ToAddress", ',', 1));
                """);

            // Only outbound mail is trusted: inbound senders were not checked before participants existed.
            migrationBuilder.Sql(
                """
                INSERT INTO email_thread_participants ("ThreadId", "Address")
                SELECT DISTINCT m."ThreadId", lower(btrim(a.address))
                FROM email_messages m
                JOIN email_threads t ON t."Id" = m."ThreadId"
                CROSS JOIN LATERAL unnest(m."ToAddresses" || m."FromAddress"::text) AS a(address)
                WHERE m."Direction" = 'Outbound'
                  AND btrim(a.address) <> ''
                  AND split_part(lower(btrim(a.address)), '@', 2) <> split_part(t."ReplyAlias", '@', 2);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE email_messages
                SET "ToAddress" = left(array_to_string("ToAddresses", ', '), 320)
                WHERE cardinality("ToAddresses") > 1;
                """);

            migrationBuilder.DropTable(
                name: "email_thread_participants");

            migrationBuilder.DropIndex(
                name: "IX_email_threads_application_id",
                table: "email_threads");

            migrationBuilder.DropIndex(
                name: "IX_email_outbox_redaction",
                table: "email_outbox");

            migrationBuilder.DropIndex(
                name: "IX_email_messages_thread_idempotency_unique",
                table: "email_messages");

            migrationBuilder.DropColumn(
                name: "CompanyId",
                table: "email_threads");

            migrationBuilder.DropColumn(
                name: "BodyRedactedAtUtc",
                table: "email_outbox");

            migrationBuilder.DropColumn(
                name: "InReplyTo",
                table: "email_outbox");

            migrationBuilder.DropColumn(
                name: "MessageId",
                table: "email_outbox");

            migrationBuilder.DropColumn(
                name: "References",
                table: "email_outbox");

            migrationBuilder.DropColumn(
                name: "ReplyTo",
                table: "email_outbox");

            migrationBuilder.DropColumn(
                name: "ThreadId",
                table: "email_outbox");

            migrationBuilder.DropColumn(
                name: "IdempotencyKey",
                table: "email_messages");

            migrationBuilder.DropColumn(
                name: "ToAddresses",
                table: "email_messages");

            migrationBuilder.CreateIndex(
                name: "IX_email_threads_application_id",
                table: "email_threads",
                column: "ApplicationId");
        }
    }
}
