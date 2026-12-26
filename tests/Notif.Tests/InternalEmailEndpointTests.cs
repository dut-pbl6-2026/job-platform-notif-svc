using System.Net;
using Microsoft.EntityFrameworkCore;
using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Core.Interfaces;
using Notif.Infrastructure.Services;
using Xunit;

namespace Notif.Tests;

/// <summary>
/// The service-to-service email endpoint used by app-svc: outbox, idempotency and application threads.
/// Needs PostgreSQL: set TEST_POSTGRES or run one on localhost:5432.
/// </summary>
public class InternalEmailEndpointTests
{
    private const string Candidate = "candidate@example.test";
    private const string Recruiter = "recruiter@example.test";

    private static object Mail(
        string to = Candidate,
        string subject = "Mời phỏng vấn",
        string html = "<p>Hẹn bạn 9h.</p>",
        string? text = null,
        string? icsFileName = null,
        string? icsContent = null,
        string? idempotencyKey = null,
        Guid? applicationId = null,
        Guid? companyId = null,
        string[]? participants = null) => new
        {
            to,
            subject,
            html,
            text,
            icsFileName,
            icsContent,
            idempotencyKey,
            applicationId,
            companyId,
            participants,
        };

    [Theory]
    [InlineData("wrong")]
    [InlineData(null)]
    public async Task BadOrMissingToken_Returns401AndQueuesNothing(string? token)
    {
        await using var host = await EmailTestHost.StartAsync();

        var response = await host.SendInternalAsync(Mail(), token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using var db = host.Db();
        Assert.Empty(await db.EmailOutboxMessages.ToListAsync());
    }

    public static TheoryData<object> InvalidRequests => new()
    {
        Mail(to: "", subject: "", html: ""),
        Mail(to: "not-an-address"),
        Mail(to: "a@example.test, b@example.test"),
        Mail(subject: new string('s', 257)),
        Mail(html: new string('h', 200_001)),
        Mail(icsContent: new string('a', 300 * 1024)),
        Mail(idempotencyKey: new string('k', 201)),
        Mail(applicationId: Guid.Empty),
        Mail(applicationId: Guid.NewGuid(), participants: ["nobody"]),
        Mail(participants: Enumerable.Range(0, 51).Select(i => $"p{i}@example.test").ToArray()),
    };

    [Theory]
    [MemberData(nameof(InvalidRequests), DisableDiscoveryEnumeration = true)]
    public async Task InvalidRequest_Returns400AndQueuesNothing(object request)
    {
        await using var host = await EmailTestHost.StartAsync();

        var response = await host.SendInternalAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var db = host.Db();
        Assert.Empty(await db.EmailOutboxMessages.ToListAsync());
        Assert.Empty(await db.EmailThreads.ToListAsync());
    }

    [Fact]
    public async Task WithoutAnApplication_QueuesWithoutAThread()
    {
        await using var host = await EmailTestHost.StartAsync();

        var response = await host.SendInternalAsync(Mail(to: "Lan <Candidate@Example.Test>"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("""{"threadId":null,"queued":true}""", await response.Content.ReadAsStringAsync());
        await using var db = host.Db();
        var outbox = Assert.Single(await db.EmailOutboxMessages.ToListAsync());
        Assert.Equal(EmailOutboxStatus.Pending, outbox.Status);
        Assert.Equal(Candidate, outbox.ToAddress);
        Assert.Equal("Hẹn bạn 9h.", outbox.TextBody);
        Assert.Null(outbox.ReplyTo);
        Assert.Empty(await db.EmailThreads.ToListAsync());
    }

    [Fact]
    public async Task WithAnApplication_CreatesTheThreadAndRecordsTheMessage()
    {
        await using var host = await EmailTestHost.StartAsync();
        var applicationId = Guid.NewGuid();
        var companyId = Guid.NewGuid();

        var response = await host.SendInternalAsync(Mail(
            applicationId: applicationId,
            companyId: companyId,
            participants:
            [
                "Recruiter <RECRUITER@example.test>",
                Candidate,
                EmailTestHost.Sender,
                "app-x@" + EmailTestHost.ReplyDomain,
            ]));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var threadId = (await EmailTestHost.ReadJsonAsync(response)).GetProperty("threadId").GetGuid();

        await using var db = host.Db();
        var thread = Assert.Single(await db.EmailThreads.ToListAsync());
        Assert.Equal(threadId, thread.Id);
        Assert.Equal(applicationId, thread.ApplicationId);
        Assert.Equal(companyId, thread.CompanyId);
        Assert.Equal(ReplyAlias.Create(threadId, EmailTestHost.ReplyDomain), thread.ReplyAlias);

        var participants = await db.EmailThreadParticipants.Select(p => p.Address).OrderBy(a => a).ToListAsync();
        Assert.Equal([Candidate, Recruiter], participants);

        var message = Assert.Single(await db.EmailMessages.ToListAsync());
        Assert.Equal(EmailDirection.Outbound, message.Direction);
        Assert.Equal(EmailTestHost.Sender, message.FromAddress);
        Assert.Equal([Candidate], message.ToAddresses);
        Assert.Matches($"^<[0-9a-f]{{32}}@{EmailTestHost.ReplyDomain}>$", message.MessageId);

        var outbox = Assert.Single(await db.EmailOutboxMessages.ToListAsync());
        Assert.Equal(threadId, outbox.ThreadId);
        Assert.Equal(thread.ReplyAlias, outbox.ReplyTo);
        Assert.Equal(message.MessageId, outbox.MessageId);
        Assert.Null(outbox.InReplyTo);
        Assert.Null(outbox.References);
    }

    [Fact]
    public async Task ALaterSend_ReusesTheThreadAndAnswersTheEarlierMessage()
    {
        await using var host = await EmailTestHost.StartAsync();
        var applicationId = Guid.NewGuid();

        var first = await host.OpenThreadAsync(applicationId, Candidate);
        var second = await host.OpenThreadAsync(applicationId, Candidate, Recruiter);

        Assert.Equal(first, second);
        await using var db = host.Db();
        var messages = await db.EmailMessages.OrderBy(m => m.SentAtUtc).ToListAsync();
        Assert.Equal(2, messages.Count);
        Assert.Equal(messages[0].MessageId, messages[1].InReplyTo);
        Assert.Equal(messages[0].MessageId, messages[1].References);
        var outbox = await db.EmailOutboxMessages.OrderBy(m => m.CreatedAt).ToListAsync();
        Assert.Equal(messages[0].MessageId, outbox[1].InReplyTo);
        Assert.Equal(2, await db.EmailThreadParticipants.CountAsync());
    }

    [Fact]
    public async Task SameIdempotencyKey_QueuesOnceAndReturnsTheSameThread()
    {
        await using var host = await EmailTestHost.StartAsync();
        var request = Mail(applicationId: Guid.NewGuid(), idempotencyKey: "interview-1:invite");

        var first = await host.SendInternalAsync(request);
        var replay = await host.SendInternalAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        await using var db = host.Db();
        Assert.Single(await db.EmailOutboxMessages.ToListAsync());
        Assert.Single(await db.EmailMessages.ToListAsync());
    }

    [Fact]
    public async Task ConcurrentSends_CreateOneThreadAndOneSendPerKey()
    {
        await using var host = await EmailTestHost.StartAsync();
        var applicationId = Guid.NewGuid();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).SelectMany(key => Enumerable.Repeat(key, 2))
            .Select(key => host.SendInternalAsync(
                Mail(applicationId: applicationId, idempotencyKey: $"key-{key}", icsContent: "BEGIN:VCALENDAR"))));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        await using var db = host.Db();
        Assert.Single(await db.EmailThreads.ToListAsync());
        Assert.Equal(4, await db.EmailOutboxMessages.CountAsync());
        Assert.Equal(4, await db.EmailMessages.CountAsync());
        Assert.Equal(4, await db.EmailAttachments.CountAsync());
        Assert.Equal(4, Directory.GetFiles(host.AttachmentRoot, "*", SearchOption.AllDirectories).Length);
    }

    private sealed class CapturingSender : INotificationService
    {
        public OutgoingEmail? Sent { get; private set; }

        public Task SendAsync(string to, string subject, string htmlBody, string textBody, CancellationToken ct = default) =>
            throw new InvalidOperationException("The outbox sends the whole message.");

        public Task SendAsync(OutgoingEmail email, CancellationToken ct = default)
        {
            Sent = email;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task IcsInvite_GoesThroughTheOutboxWithItsHeadersAndJoinsTheThread()
    {
        await using var host = await EmailTestHost.StartAsync();
        var ics = "BEGIN:VCALENDAR\r\nEND:VCALENDAR";

        await host.SendInternalAsync(Mail(applicationId: Guid.NewGuid(), icsFileName: "../invite.ics", icsContent: ics));

        await using var db = host.Db();
        var sender = new CapturingSender();
        var result = await new EmailOutboxProcessor(new EfEmailOutboxStore(db), sender)
            .ProcessNextAsync(DateTime.UtcNow, CancellationToken.None);

        Assert.Equal(EmailOutboxOutcome.Sent, result.Outcome);
        var sent = sender.Sent!;
        Assert.Equal("invite.ics", sent.Attachment!.FileName);
        Assert.Equal("text/calendar", sent.Attachment.ContentType);
        Assert.Equal(ics, System.Text.Encoding.UTF8.GetString(sent.Attachment.Content));
        Assert.StartsWith("app-", sent.Headers!.ReplyTo, StringComparison.Ordinal);
        Assert.NotNull(sent.Headers.MessageId);

        var attachment = Assert.Single(await db.EmailAttachments.ToListAsync());
        Assert.Equal("invite.ics", attachment.FileName);
        Assert.True(File.Exists(Path.Combine(host.AttachmentRoot, attachment.StorageKey)));
    }

    [Fact]
    public async Task WithoutAReplyDomain_TheMailIsStillQueuedButNoThreadExists()
    {
        await using var host = await EmailTestHost.StartAsync(replyDomain: null);

        var response = await host.SendInternalAsync(Mail(applicationId: Guid.NewGuid()));

        Assert.Equal("""{"threadId":null,"queued":true}""", await response.Content.ReadAsStringAsync());
        await using var db = host.Db();
        Assert.Single(await db.EmailOutboxMessages.ToListAsync());
        Assert.Empty(await db.EmailThreads.ToListAsync());
    }
}
