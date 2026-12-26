using System.Text;
using Notif.Core.Email;
using Notif.Core.Entities;
using Xunit;

namespace Notif.Tests;

public class EmailPolicyTests
{
    [Fact]
    public void ReplyAlias_round_trips()
    {
        var threadId = Guid.NewGuid();
        var alias = ReplyAlias.Create(threadId, "reply.example.test");

        Assert.Equal(threadId, ReplyAlias.Parse(alias, "reply.example.test"));
        Assert.Equal(threadId, ReplyAlias.Parse(alias.ToUpperInvariant(), "REPLY.EXAMPLE.TEST"));
    }

    [Theory]
    [InlineData("app-not-a-guid@reply.example.test")]
    [InlineData("other-11111111111111111111111111111111@reply.example.test")]
    public void ReplyAlias_rejects_foreign_local_parts(string address)
    {
        Assert.Null(ReplyAlias.Parse(address, "reply.example.test"));
    }

    [Fact]
    public void ReplyAlias_rejects_a_foreign_domain()
    {
        var alias = ReplyAlias.Create(Guid.NewGuid(), "reply.example.test");

        Assert.Null(ReplyAlias.Parse(alias, "other.example.test"));
        Assert.Null(ReplyAlias.Parse(null, "reply.example.test"));
    }

    [Fact]
    public void Inbound_signature_verifies_only_the_same_body_secret_and_recent_timestamp()
    {
        var body = Encoding.UTF8.GetBytes("{\"subject\":\"hello\"}");
        var now = DateTimeOffset.UtcNow;
        var at = now.ToUnixTimeSeconds();
        var signature = InboundEmailSecurity.ComputeSignature("secret", at, body);
        bool Verify(string? provided, string? secret, byte[] content, DateTimeOffset when, string? timestamp = null) =>
            InboundEmailSecurity.VerifySignature(provided, timestamp ?? at.ToString(), secret, content, when);

        Assert.True(Verify(signature, "secret", body, now));
        Assert.True(Verify(signature.ToUpperInvariant(), "secret", body, now.AddMinutes(4)));
        Assert.False(Verify(signature, "other", body, now));
        Assert.False(Verify(signature, "secret", Encoding.UTF8.GetBytes("{}"), now));
        Assert.False(Verify(signature, "secret", body, now.AddMinutes(6)));
        Assert.False(Verify(signature, "secret", body, now.AddMinutes(-6)));
        Assert.False(Verify(signature, "secret", body, now, (at + 1).ToString()));
        Assert.False(Verify(signature, "secret", body, now, "soon"));
        Assert.False(Verify(null, "secret", body, now));
        Assert.False(Verify(signature, null, body, now));
    }

    [Fact]
    public void Message_id_chain_keeps_the_newest_ids_within_the_limit()
    {
        var references = string.Join(' ', Enumerable.Range(0, 100).Select(i => $"<{i:D3}-{new string('x', 30)}@h>"));

        var chain = MessageIds.Chain(references, "<last@h>");

        Assert.True(chain.Length <= EmailMessage.ReferencesMaxLength);
        Assert.EndsWith("<last@h>", chain, StringComparison.Ordinal);
        Assert.DoesNotContain("<000-", chain, StringComparison.Ordinal);
        Assert.Equal("<a@h> <b@h>", MessageIds.Chain("a@h", "<b@h>"));
    }

    [Fact]
    public void Reply_subject_stays_within_the_column()
    {
        Assert.Equal(
            EmailMessage.SubjectMaxLength,
            EmailParticipantPolicy.ReplySubject(new string('s', EmailMessage.SubjectMaxLength)).Length);
    }

    [Fact]
    public void Thread_matcher_prefers_the_reply_alias_then_references()
    {
        var fromAlias = Guid.NewGuid();
        var fromReference = Guid.NewGuid();
        var map = new Dictionary<string, Guid> { ["<root@example.test>"] = fromReference };

        Assert.Equal(fromAlias, EmailThreadMatcher.Match(fromAlias, ["<root@example.test>"], map));
        Assert.Equal(fromReference, EmailThreadMatcher.Match(null, ["<root@example.test>"], map));
        Assert.Null(EmailThreadMatcher.Match(null, ["<unknown@example.test>"], map));
        Assert.Null(EmailThreadMatcher.Match(null, [], map));
    }

    [Fact]
    public void Outbox_policy_backs_off_then_gives_up()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), EmailOutboxPolicy.DelayFor(1));
        Assert.Equal(TimeSpan.FromMinutes(2), EmailOutboxPolicy.DelayFor(2));
        Assert.Equal(TimeSpan.FromMinutes(4), EmailOutboxPolicy.DelayFor(3));
        Assert.Equal(TimeSpan.FromMinutes(30), EmailOutboxPolicy.DelayFor(7));
        Assert.Equal(TimeSpan.FromMinutes(30), EmailOutboxPolicy.DelayFor(50));

        Assert.False(EmailOutboxPolicy.ShouldGiveUp(EmailOutboxPolicy.MaxAttempts - 1));
        Assert.True(EmailOutboxPolicy.ShouldGiveUp(EmailOutboxPolicy.MaxAttempts));
        Assert.Null(EmailOutboxPolicy.NextAttemptAt(EmailOutboxPolicy.MaxAttempts, DateTime.UtcNow));
        Assert.NotNull(EmailOutboxPolicy.NextAttemptAt(1, DateTime.UtcNow));
    }

    [Fact]
    public void Retention_policy_expires_bodies_after_one_year()
    {
        var created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(created.AddDays(365), EmailRetentionPolicy.BodyExpiresAt(created));
        Assert.False(EmailRetentionPolicy.IsBodyExpired(created, created.AddDays(364)));
        Assert.True(EmailRetentionPolicy.IsBodyExpired(created, created.AddDays(365)));
    }

    [Fact]
    public void EmailMessage_redacts_its_body_once()
    {
        var sentAt = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var message = new EmailMessage(
            Guid.NewGuid(), EmailDirection.Inbound, "<id@example.test>",
            "candidate@example.test", "app@example.test", "Subject", "Body", sentAt);

        var now = sentAt.AddDays(366);
        Assert.True(message.IsBodyExpired(now));

        message.RedactBody();
        message.RedactBody();

        Assert.Equal("[redacted]", message.Body);
        Assert.NotNull(message.BodyRedactedAtUtc);
        Assert.False(message.IsBodyExpired(now));
    }

    [Fact]
    public void EmailThread_records_the_latest_message()
    {
        var thread = new EmailThread(Guid.NewGuid(), "Subject", "app-x@reply.example.test");
        var later = thread.LastMessageAt.AddMinutes(5);

        thread.RecordMessage(later);
        Assert.Equal(later, thread.LastMessageAt);

        thread.RecordMessage(later.AddMinutes(-5));
        Assert.Equal(later, thread.LastMessageAt);
    }

    [Fact]
    public void EmailThread_validates_its_input()
    {
        Assert.Throws<ArgumentException>(() => new EmailThread(Guid.Empty, "s", "a@b.test"));
        Assert.Throws<ArgumentException>(() => new EmailThread(Guid.NewGuid(), " ", "a@b.test"));
        Assert.Throws<ArgumentException>(() => new EmailThread(Guid.NewGuid(), "s", " "));
    }
}
