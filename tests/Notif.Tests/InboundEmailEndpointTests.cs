using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Notif.Api.Endpoints;
using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Core.Interfaces;
using Notif.Infrastructure.Data;
using Notif.Infrastructure.Services;
using Xunit;

namespace Notif.Tests;

/// <summary>
/// DB-backed tests for the signed inbound-email webhook (EMAIL-02..04): signature, replay window,
/// idempotency, thread matching, sender membership and attachment storage.
/// Needs PostgreSQL: set TEST_POSTGRES or run one on localhost:5432.
/// </summary>
public class InboundEmailEndpointTests : IAsyncLifetime
{
    private const string Candidate = "candidate@example.test";
    private const string Recruiter = "recruiter@example.test";

    private EmailTestHost _host = null!;
    private Guid _threadId;
    private string _alias = "";

    public async Task InitializeAsync()
    {
        _host = await EmailTestHost.StartAsync();
        _threadId = await _host.OpenThreadAsync(Guid.NewGuid(), Candidate, Recruiter);
        _alias = ReplyAlias.Create(_threadId, EmailTestHost.ReplyDomain);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private object Payload(
        string providerId = "provider-1",
        string messageId = "<m1@example.test>",
        string? to = null,
        string from = Candidate,
        string? subject = "Re: Interview",
        string? inReplyTo = null,
        string? references = null,
        object? attachment = null,
        string? receivedAtUtc = null) => new
        {
            providerMessageId = providerId,
            messageId,
            from,
            to = to ?? _alias,
            subject,
            text = "Cảm ơn nhà tuyển dụng.",
            inReplyTo,
            references,
            receivedAtUtc,
            attachments = attachment is null ? null : new[] { attachment },
        };

    private static object Attachment(string fileName) => new
    {
        fileName,
        contentType = "application/pdf",
        contentBase64 = Convert.ToBase64String([1, 2, 3]),
    };

    private async Task<List<EmailMessage>> InboundAsync()
    {
        await using var db = _host.Db();
        return await db.EmailMessages
            .Where(m => m.Direction == EmailDirection.Inbound)
            .OrderBy(m => m.SentAtUtc)
            .ToListAsync();
    }

    [Fact]
    public async Task SignedInbound_IsStoredWithAttachment()
    {
        var response = await _host.DeliverAsync(Payload(attachment: Attachment("cv.pdf")));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var message = Assert.Single(await InboundAsync());
        Assert.Equal(_threadId, message.ThreadId);
        Assert.Equal(message.SentAtUtc.AddDays(365), message.BodyExpiresAtUtc);

        await using var db = _host.Db();
        var attachment = Assert.Single(await db.EmailAttachments.ToListAsync());
        Assert.Equal(message.Id, attachment.MessageId);
        Assert.Equal("cv.pdf", attachment.FileName);
        Assert.Equal(3, attachment.SizeBytes);
        Assert.True(File.Exists(Path.Combine(_host.AttachmentRoot, attachment.StorageKey)));
        Assert.Equal(_threadId, (await db.InboundEmailReceipts.SingleAsync()).ThreadId);
    }

    [Fact]
    public async Task AnAttachmentNameWithoutAFileName_DoesNotFailTheDelivery()
    {
        var response = await _host.DeliverAsync(Payload(attachment: Attachment("folder/")));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await using var db = _host.Db();
        Assert.Equal("attachment", (await db.EmailAttachments.SingleAsync()).FileName);
    }

    [Fact]
    public async Task NamedAddressForms_AreReducedToTheBareAddress()
    {
        var response = await _host.DeliverAsync(Payload(
            from: "\"Nguyễn, Lan\" <Candidate@Example.Test>",
            to: $"Someone <someone@elsewhere.test>, Job Platform <{_alias.ToUpperInvariant()}>"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var message = Assert.Single(await InboundAsync());
        Assert.Equal(Candidate, message.FromAddress);
        Assert.Equal("someone@elsewhere.test", message.ToAddress);
        Assert.Equal(["someone@elsewhere.test", _alias], message.ToAddresses);
    }

    [Fact]
    public async Task ASenderOutsideTheThread_IsDroppedWithTheSameAnswerAsAParticipant()
    {
        var kept = await _host.DeliverAsync(Payload());
        var dropped = await _host.DeliverAsync(Payload(
            "provider-2", "<m2@example.test>", from: "stranger@example.test", attachment: Attachment("x.pdf")));

        Assert.Equal(kept.StatusCode, dropped.StatusCode);
        Assert.Equal(await kept.Content.ReadAsStringAsync(), await dropped.Content.ReadAsStringAsync());
        Assert.Single(await InboundAsync());
        Assert.False(Directory.Exists(_host.AttachmentRoot));

        await using var db = _host.Db();
        Assert.Null((await db.InboundEmailReceipts.SingleAsync(r => r.ProviderMessageId == "provider-2")).ThreadId);
        Assert.DoesNotContain(await db.EmailThreadParticipants.ToListAsync(), p => p.Address == "stranger@example.test");
    }

    [Fact]
    public async Task DuplicateProviderMessage_IsIdempotent()
    {
        Assert.Equal(HttpStatusCode.Accepted, (await _host.DeliverAsync(Payload())).StatusCode);

        var second = await _host.DeliverAsync(Payload());

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Single(await InboundAsync());
        await using var db = _host.Db();
        Assert.Single(await db.InboundEmailReceipts.ToListAsync());
    }

    [Fact]
    public async Task SameMessageIdUnderANewProviderId_IsADuplicate()
    {
        await _host.DeliverAsync(Payload());

        var second = await _host.DeliverAsync(Payload(providerId: "provider-9"));

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Single(await InboundAsync());
    }

    [Fact]
    public async Task ConcurrentDeliveries_StoreTheMessageOnce()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => _host.DeliverAsync(
            Payload(providerId: $"provider-{i % 2}", attachment: Attachment("cv.pdf")))));

        Assert.All(responses, response => Assert.True(response.IsSuccessStatusCode, response.StatusCode.ToString()));
        Assert.Single(await InboundAsync());
        Assert.Single(Directory.GetFiles(_host.AttachmentRoot, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("2026-01-02T10:00:00+07:00", "2026-01-02T03:00:00Z")]
    [InlineData("2026-01-02T10:00:00", "2026-01-02T10:00:00Z")]
    [InlineData("2026-01-02T10:00:00Z", "2026-01-02T10:00:00Z")]
    public async Task ReceivedTime_IsStoredAsUtc(string received, string expected)
    {
        var response = await _host.DeliverAsync(Payload(receivedAtUtc: received));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(DateTimeOffset.Parse(expected).UtcDateTime, Assert.Single(await InboundAsync()).SentAtUtc);
    }

    [Fact]
    public async Task AFutureReceivedTime_CannotPostponeRedaction()
    {
        await _host.DeliverAsync(Payload(receivedAtUtc: "2099-01-01T00:00:00Z"));

        Assert.True(Assert.Single(await InboundAsync()).SentAtUtc <= DateTime.UtcNow);
    }

    [Fact]
    public async Task BlankSubject_IsAccepted()
    {
        var response = await _host.DeliverAsync(Payload(subject: "  "));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("(no subject)", Assert.Single(await InboundAsync()).Subject);
    }

    [Theory]
    [InlineData(-6)]
    [InlineData(6)]
    public async Task SignatureOutsideTheReplayWindow_IsRejected(int minutes)
    {
        var response = await _host.DeliverAsync(Payload(), DateTimeOffset.UtcNow.AddMinutes(minutes));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await InboundAsync());
    }

    [Fact]
    public async Task WrongSecretOrRewrittenTimestamp_IsRejected()
    {
        var wrongSecret = await _host.DeliverAsync(Payload(), secret: "other");
        var rewritten = await _host.DeliverAsync(
            Payload(),
            signedAt: DateTimeOffset.UtcNow.AddMinutes(-60),
            timestampHeader: DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
        var unsigned = await _host.Client.PostAsync(
            "/api/internal/email/inbound", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.All(
            [wrongSecret, rewritten, unsigned],
            response => Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode));
        await using var db = _host.Db();
        Assert.Empty(await db.InboundEmailReceipts.ToListAsync());
    }

    [Fact]
    public async Task UnmatchedMail_RecordsAReceiptButNoMessage()
    {
        var response = await _host.DeliverAsync(Payload(
            to: ReplyAlias.Create(Guid.NewGuid(), EmailTestHost.ReplyDomain)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(await InboundAsync());
        await using var db = _host.Db();
        Assert.Null((await db.InboundEmailReceipts.SingleAsync()).ThreadId);
    }

    [Fact]
    public async Task AnUnfilledSecretTemplate_IsNotAccepted()
    {
        _host.Config[EmailSettings.InboundSecretKey] = "__SET_VIA_INFISICAL__";

        var response = await _host.DeliverAsync(Payload(), secret: "__SET_VIA_INFISICAL__");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(await InboundAsync());
    }

    [Theory]
    [InlineData(Candidate, 1)]
    [InlineData("stranger@example.test", 0)]
    public async Task ReferencesMatch_OnlyForAParticipant(string from, int stored)
    {
        await using var db = _host.Db();
        var sent = await db.EmailMessages.SingleAsync();

        await _host.DeliverAsync(Payload(
            to: "unknown@elsewhere.test", from: from, inReplyTo: sent.MessageId.Trim('<', '>')));

        Assert.Equal(stored, (await InboundAsync()).Count);
    }

    private sealed class RecordingEmailSender : INotificationService
    {
        public int Calls { get; private set; }

        public Task SendAsync(string to, string subject, string htmlBody, string textBody, CancellationToken ct = default) =>
            SendAsync(to, subject, htmlBody, textBody, null, ct);

        public Task SendAsync(
            string to,
            string subject,
            string htmlBody,
            string textBody,
            EmailAttachment? attachment,
            CancellationToken ct = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Outbox_claims_and_marks_a_message_sent_on_postgres()
    {
        await using var db = _host.Db();
        var sender = new RecordingEmailSender();
        var processor = new EmailOutboxProcessor(new EfEmailOutboxStore(db), sender);

        var result = await processor.ProcessNextAsync(DateTime.UtcNow, CancellationToken.None);

        Assert.Equal(EmailOutboxOutcome.Sent, result.Outcome);
        Assert.Equal(1, sender.Calls);
        var stored = await db.EmailOutboxMessages.SingleAsync();
        Assert.Equal(EmailOutboxStatus.Sent, stored.Status);
        Assert.NotNull(stored.SentAtUtc);
    }

    private sealed class FailingSender : INotificationService
    {
        public Task SendAsync(
            string to, string subject, string htmlBody, string textBody, CancellationToken ct = default) =>
            Task.FromException(new InvalidOperationException("SMTP down"));
    }

    [Fact]
    public async Task Outbox_gives_up_after_the_maximum_attempts_on_postgres()
    {
        await using var db = _host.Db();
        var processor = new EmailOutboxProcessor(new EfEmailOutboxStore(db), new FailingSender());
        for (var attempt = 0; attempt < EmailOutboxPolicy.MaxAttempts; attempt++)
        {
            await processor.ProcessNextAsync(
                DateTime.UtcNow.AddMinutes(attempt * 31), CancellationToken.None);
        }

        var stored = await db.EmailOutboxMessages.SingleAsync();
        Assert.Equal(EmailOutboxStatus.Failed, stored.Status);
        Assert.Equal(EmailOutboxPolicy.MaxAttempts, stored.Attempts);
        Assert.Contains("SMTP down", stored.LastError, StringComparison.Ordinal);
    }

    private static int Status(IResult result) =>
        ((IStatusCodeHttpResult)result).StatusCode ?? 200;

    private static string Body(IResult result) =>
        System.Text.Json.JsonSerializer.Serialize(((IValueHttpResult)result).Value);

    private sealed class FakeEmailLookup(string? email) : IUserEmailLookup
    {
        public Task<string?> FindEmailAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult(email);
    }

    [Fact]
    public async Task History_is_admin_wide_and_user_scoped()
    {
        await using var db = _host.Db();
        db.NotificationLogs.Add(new NotificationLog(
            Guid.NewGuid(), Guid.NewGuid(), "application.updated", "Reviewed",
            "a@example.test", "Subject A", "template"));
        db.NotificationLogs.Add(new NotificationLog(
            Guid.NewGuid(), Guid.NewGuid(), "application.updated", "Reviewed",
            "b@example.test", "Subject B", "template"));
        await db.SaveChangesAsync();

        var admin = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [
                new(System.Security.Claims.ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new(System.Security.Claims.ClaimTypes.Role, "Admin"),
            ],
            "Test"));

        var adminResult = await NotificationHistoryEndpoint.HandleAsync(
            admin, null, null, 1, 20, db, new FakeEmailLookup(null));
        Assert.Equal(200, Status(adminResult));
        Assert.Contains("Subject A", Body(adminResult), StringComparison.Ordinal);

        var candidate = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [
                new(System.Security.Claims.ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new(System.Security.Claims.ClaimTypes.Role, "User"),
            ],
            "Test"));

        var mine = await NotificationHistoryEndpoint.HandleAsync(
            candidate, null, null, 1, 20, db, new FakeEmailLookup("a@example.test"));
        Assert.Contains("Subject A", Body(mine), StringComparison.Ordinal);
        Assert.DoesNotContain("Subject B", Body(mine), StringComparison.Ordinal);

        var badToken = await NotificationHistoryEndpoint.HandleAsync(
            admin, "wrong-token", "expected-token", 1, 20, db, new FakeEmailLookup(null));
        Assert.Equal(401, Status(badToken));
    }

    private sealed class RecordingTelegramSender : ITelegramSender
    {
        public long? ChatId { get; private set; }
        public string? Text { get; private set; }

        public Task SendMessageAsync(long chatId, string text, CancellationToken ct = default)
        {
            ChatId = chatId;
            Text = text;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Telegram_subscribe_persists_a_subscription_on_postgres()
    {
        await using var db = _host.Db();
        var sender = new RecordingTelegramSender();
        var handler = new TelegramUpdateHandler(
            db, sender, NullLogger<TelegramUpdateHandler>.Instance);

        await handler.HandleAsync(
            """{"update_id":1,"message":{"message_id":1,"chat":{"id":987654},"text":"/subscribe"}}""");

        var subscription = await db.TelegramSubscriptions.SingleAsync();
        Assert.Equal(987654, subscription.ChatId);
        Assert.True(subscription.IsActive);
        Assert.Equal(987654, sender.ChatId);
        Assert.False(string.IsNullOrWhiteSpace(sender.Text));
    }

    [Fact]
    public async Task Hosted_telegram_webhook_dispatches_a_subscribe_on_postgres()
    {
        const string secret = "telegram-test-secret";
        await using var database = await PostgresTestDatabase.CreateAsync();
        var sender = new RecordingTelegramSender();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        builder.Services.AddDbContext<NotifDbContext>(options => options.UseNpgsql(database.ConnectionString));
        builder.Services.AddSingleton<ITelegramSender>(sender);
        builder.Services.AddScoped<TelegramUpdateHandler>();

        await using var app = builder.Build();
        app.MapPost("/api/notifications/telegram/webhook", async (HttpContext ctx, TelegramUpdateHandler handler) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            return await TelegramWebhookEndpoint.HandleAsync(
                ctx.Request.Headers[TelegramWebhookEndpoint.SecretHeader].FirstOrDefault(),
                secret,
                body,
                handler,
                ctx.RequestAborted);
        });
        await app.StartAsync();

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/notifications/telegram/webhook")
        {
            Content = new StringContent(
                """{"update_id":2,"message":{"message_id":2,"chat":{"id":555},"text":"/subscribe"}}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add(TelegramWebhookEndpoint.SecretHeader, secret);

        var response = await app.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = database.Context();
        var subscription = await db.TelegramSubscriptions.SingleAsync(candidate => candidate.ChatId == 555);
        Assert.True(subscription.IsActive);
        Assert.Equal(555, sender.ChatId);
    }
}
