using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Notif.Tests;

/// <summary>The threading migration on PostgreSQL: set TEST_POSTGRES or run one on localhost:5432.</summary>
public class EmailThreadingMigrationTests
{
    [Fact]
    public async Task UpSplitsStoredRecipients_AndDownRestoresThem()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(migrate: false);
        await using var db = database.Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("AddEmailInboxOutbox");

        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO email_threads VALUES
                ('11111111-1111-1111-1111-111111111111', gen_random_uuid(), 's', 'app-1@reply.example.test', now(), now(), now());
            INSERT INTO email_messages
                ("Id", "ThreadId", "Direction", "MessageId", "FromAddress", "ToAddress", "Subject", "Body",
                 "SentAtUtc", "BodyExpiresAtUtc", "CreatedAt", "UpdatedAt")
            VALUES
                (gen_random_uuid(), '11111111-1111-1111-1111-111111111111', 'Outbound', '<a>', 'R@example.test',
                 'a@example.test, b@example.test', 's', 'b', now(), now(), now(), now()),
                (gen_random_uuid(), '11111111-1111-1111-1111-111111111111', 'Inbound', '<b>', 'stranger@example.test',
                 'app-1@reply.example.test', 's', 'b', now(), now(), now(), now());
            """);

        await migrator.MigrateAsync();

        var participants = await db.EmailThreadParticipants.Select(p => p.Address).OrderBy(a => a).ToListAsync();
        Assert.Equal(["a@example.test", "b@example.test", "r@example.test"], participants);
        var outbound = await db.EmailMessages.AsNoTracking().SingleAsync(m => m.MessageId == "<a>");
        Assert.Equal("a@example.test", outbound.ToAddress);
        Assert.Equal(["a@example.test", "b@example.test"], outbound.ToAddresses);

        await migrator.MigrateAsync("AddEmailInboxOutbox");

        var restored = await db.Database
            .SqlQueryRaw<string>("""SELECT "ToAddress" AS "Value" FROM email_messages WHERE "MessageId" = '<a>'""")
            .SingleAsync();
        Assert.Equal("a@example.test, b@example.test", restored);

        await migrator.MigrateAsync();
    }
}
