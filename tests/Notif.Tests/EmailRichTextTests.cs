using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Core.Interfaces;
using Xunit;

namespace Notif.Tests;

/// <summary>Rich-text bodies, Cc headers and their redaction/outbox behaviour (no database needed).</summary>
public class EmailRichTextTests
{
    [Fact]
    public void Sanitize_StripsActiveContent_ButKeepsFormattingAndLinks()
    {
        var html = EmailHtml.Sanitize(
            "<p style=\"color:red\" onclick=\"steal()\">Hi <strong>there</strong></p>" +
            "<script>alert(1)</script><iframe src=\"https://evil.test\"></iframe>" +
            "<p><a href=\"javascript:alert(2)\">bad</a> <a href=\"https://vialo.vn/jobs\">good</a></p>" +
            "<img src=\"https://tracker.test/p.gif\">" +
            "<!-- comment -->");

        Assert.Contains("<strong>there</strong>", html);
        Assert.Contains("href=\"https://vialo.vn/jobs\"", html);
        Assert.DoesNotContain("script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("iframe", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("style=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("comment", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlainTextAndHasText_IgnoreTagsAndWhitespace()
    {
        Assert.Equal("Hello world", EmailHtml.ToPlainText("<p>Hello&nbsp;<strong>world</strong></p>"));
        Assert.False(EmailHtml.HasText("<p> &nbsp; </p>"));
        Assert.False(EmailHtml.HasText(EmailHtml.Sanitize("<script>alert(1)</script>")));
        Assert.True(EmailHtml.HasText("<p>Hi</p>"));
        Assert.Equal("", EmailHtml.Sanitize("<script>alert(1)</script>"));
    }

    [Fact]
    public void EmailMessage_StoresHtmlAndCc_NormalizesRecipients_AndRedactionClearsHtml()
    {
        var sentAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var message = new EmailMessage(
            Guid.NewGuid(),
            EmailDirection.Outbound,
            "<m1@example.test>",
            "noreply@example.test",
            "Candidate@Example.Test",
            "Hello",
            "Hello plain",
            sentAt,
            bodyHtml: "<p>Hello <strong>plain</strong></p>",
            ccAddresses: ["hr@example.test", "candidate@example.test", "HR@example.test", "boss@example.test"]);

        Assert.Equal(["hr@example.test", "boss@example.test"], message.CcAddresses ?? []);
        Assert.Equal("<p>Hello <strong>plain</strong></p>", message.BodyHtml);

        message.RedactBody();
        Assert.Equal("[redacted]", message.Body);
        Assert.Null(message.BodyHtml);
        Assert.NotNull(message.BodyRedactedAtUtc);
    }

    [Fact]
    public void EmailMessage_WithoutCcOrHtml_LeavesThemNull()
    {
        var message = new EmailMessage(
            Guid.NewGuid(),
            EmailDirection.Inbound,
            "<m2@example.test>",
            "candidate@example.test",
            "app@reply.example.test",
            "Re",
            "Plain body",
            DateTime.UtcNow,
            ccAddresses: ["  ", ""],
            bodyHtml: "   ");

        Assert.Null(message.CcAddresses);
        Assert.Null(message.BodyHtml);
    }

    [Fact]
    public void OutboxMessage_CarriesCcAndHtml_IntoOutgoingEmail()
    {
        var outbox = new EmailOutboxMessage(
            "key-1",
            "candidate@example.test",
            "Subject",
            "<p>Rich</p>",
            "Rich",
            DateTime.UtcNow,
            ccAddresses: ["hr@example.test", "CANDIDATE@example.test", "hr@example.test"]);

        Assert.Equal(["hr@example.test"], outbox.CcAddresses ?? []);
        var outgoing = outbox.ToOutgoingEmail();
        Assert.Equal(["hr@example.test"], outgoing.Cc);
        Assert.Equal("<p>Rich</p>", outgoing.HtmlBody);
        Assert.Equal("Rich", outgoing.TextBody);
    }
}
