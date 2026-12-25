using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Core.Interfaces;
using Xunit;

namespace Notif.Tests;

public class EmailOutboxProcessorTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

    private sealed class FakeStore(EmailOutboxMessage? next) : IEmailOutboxStore
    {
        public EmailOutboxMessage? Saved { get; private set; }

        public Task<EmailOutboxMessage?> ClaimNextAsync(DateTime nowUtc, CancellationToken cancellationToken) =>
            Task.FromResult(next);

        public Task SaveAsync(EmailOutboxMessage message, CancellationToken cancellationToken)
        {
            Saved = message;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingSender(Exception? failure = null) : INotificationService
    {
        public int Calls { get; private set; }
        public EmailAttachment? Attachment { get; private set; }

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
            Attachment = attachment;
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }
    }

    private static EmailOutboxMessage Message(byte[]? attachment = null) => new(
        "key-1",
        "candidate@example.test",
        "Tiêu đề",
        "<p>Xin chào</p>",
        "Xin chào",
        Now,
        attachment is null ? null : "invite.ics",
        attachment is null ? null : "text/calendar",
        attachment);

    private static EmailOutboxProcessor Processor(FakeStore store, RecordingSender sender) =>
        new(store, sender);

    [Fact]
    public async Task ProcessNext_sends_and_marks_sent()
    {
        var message = Message();
        var store = new FakeStore(message);
        var sender = new RecordingSender();

        var result = await Processor(store, sender).ProcessNextAsync(Now, CancellationToken.None);

        Assert.Equal(EmailOutboxOutcome.Sent, result.Outcome);
        Assert.Equal(1, sender.Calls);
        Assert.Equal(EmailOutboxStatus.Sent, message.Status);
        Assert.Equal(Now, message.SentAtUtc);
        Assert.Same(message, store.Saved);
    }

    [Fact]
    public async Task ProcessNext_failure_schedules_a_retry()
    {
        var message = Message();
        var store = new FakeStore(message);
        var sender = new RecordingSender(new InvalidOperationException("SMTP down"));

        var result = await Processor(store, sender).ProcessNextAsync(Now, CancellationToken.None);

        Assert.Equal(EmailOutboxOutcome.RetryScheduled, result.Outcome);
        Assert.Equal(EmailOutboxStatus.Pending, message.Status);
        Assert.Equal(1, message.Attempts);
        Assert.Equal(Now.AddMinutes(1), message.NextAttemptAtUtc);
        Assert.Contains("SMTP down", message.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProcessNext_gives_up_after_max_attempts()
    {
        var message = Message();
        for (var attempt = 1; attempt < EmailOutboxPolicy.MaxAttempts; attempt++)
            message.RecordFailure("boom", Now);

        var store = new FakeStore(message);
        var sender = new RecordingSender(new InvalidOperationException("still down"));

        var result = await Processor(store, sender).ProcessNextAsync(Now, CancellationToken.None);

        Assert.Equal(EmailOutboxOutcome.GivenUp, result.Outcome);
        Assert.Equal(EmailOutboxPolicy.MaxAttempts, message.Attempts);
        Assert.Equal(EmailOutboxStatus.Failed, message.Status);
    }

    [Fact]
    public async Task ProcessNext_with_nothing_pending_does_nothing()
    {
        var store = new FakeStore(null);
        var sender = new RecordingSender();

        var result = await Processor(store, sender).ProcessNextAsync(Now, CancellationToken.None);

        Assert.Equal(EmailOutboxOutcome.Idle, result.Outcome);
        Assert.Equal(0, sender.Calls);
        Assert.Null(store.Saved);
    }

    [Fact]
    public async Task ProcessNext_forwards_the_attachment()
    {
        var content = new byte[] { 1, 2, 3 };
        var store = new FakeStore(Message(content));
        var sender = new RecordingSender();

        await Processor(store, sender).ProcessNextAsync(Now, CancellationToken.None);

        Assert.NotNull(sender.Attachment);
        Assert.Equal("invite.ics", sender.Attachment.FileName);
        Assert.Equal("text/calendar", sender.Attachment.ContentType);
        Assert.Equal(content, sender.Attachment.Content);
    }

    [Fact]
    public async Task ProcessNext_cancellation_propagates_without_saving()
    {
        var store = new FakeStore(Message());
        var sender = new RecordingSender(new OperationCanceledException());
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => Processor(store, sender).ProcessNextAsync(Now, cancelled.Token));

        Assert.Null(store.Saved);
    }
}
