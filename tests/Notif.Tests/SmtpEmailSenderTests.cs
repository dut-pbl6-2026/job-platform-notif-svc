using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using Notif.Core.Interfaces;
using Notif.Infrastructure.Services;
using Xunit;

namespace Notif.Tests;

/// <summary>What actually reaches an SMTP server, captured by a minimal in-process one.</summary>
public class SmtpEmailSenderTests
{
    private static async Task<MimeMessage> SendAsync(OutgoingEmail email, string? fromName = null)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = ReceiveAsync(listener);

        var settings = new Dictionary<string, string?>
        {
            ["SMTP_HOST"] = "127.0.0.1",
            ["SMTP_PORT"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(),
            ["SMTP_FROM"] = "noreply@platform.example.test",
        };
        if (fromName is not null)
            settings["SMTP_FROM_NAME"] = fromName;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        await new SmtpEmailSender(config, NullLogger<SmtpEmailSender>.Instance).SendAsync(email);

        using var data = new MemoryStream(Encoding.UTF8.GetBytes(await received));
        return await MimeMessage.LoadAsync(data);
    }

    private static async Task<string> ReceiveAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };

        var data = new StringBuilder();
        await writer.WriteLineAsync("220 test");
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("354 go");
                while (await reader.ReadLineAsync() is { } body && body != ".")
                    data.Append(body.StartsWith('.') ? body[1..] : body).Append("\r\n");
                await writer.WriteLineAsync("250 stored");
            }
            else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("221 bye");
                break;
            }
            else
            {
                await writer.WriteLineAsync("250 ok");
            }
        }

        return data.ToString();
    }

    [Fact]
    public async Task ThreadingHeadersAndAttachment_AreOnTheWire()
    {
        var message = await SendAsync(new OutgoingEmail(
            "candidate@example.test",
            "Re: Interview",
            "<p>Hi</p>",
            "Hi",
            new EmailAttachment("invite.ics", "text/calendar", Encoding.UTF8.GetBytes("BEGIN:VCALENDAR")),
            new EmailHeaders(
                "app-1@reply.example.test",
                "<new@reply.example.test>",
                "<parent@mail.example.test>",
                "<root@mail.example.test> <parent@mail.example.test>")));

        Assert.Equal("app-1@reply.example.test", message.ReplyTo.Mailboxes.Single().Address);
        Assert.Equal("new@reply.example.test", message.MessageId);
        Assert.Equal("parent@mail.example.test", message.InReplyTo);
        Assert.Equal(["root@mail.example.test", "parent@mail.example.test"], message.References);
        Assert.Equal("invite.ics", Assert.Single(message.Attachments).ContentDisposition!.FileName);
        Assert.Equal("Vialo", message.From.Mailboxes.Single().Name);
    }

    [Fact]
    public async Task ConfiguredSenderName_IsUsedInTheFromHeader()
    {
        var message = await SendAsync(
            new OutgoingEmail("candidate@example.test", "Hello", "<p>Hi</p>", "Hi"),
            fromName: "Vialo Tuyển dụng");

        Assert.Equal("Vialo Tuyển dụng", message.From.Mailboxes.Single().Name);
        Assert.Equal("noreply@platform.example.test", message.From.Mailboxes.Single().Address);
    }

    [Fact]
    public async Task Cc_IsOnTheWire_WithoutDuplicatingTheToAddress()
    {
        var message = await SendAsync(new OutgoingEmail(
            "candidate@example.test",
            "Subject",
            "<p>Hi</p>",
            "Hi",
            Cc: ["hr@example.test", "Candidate@Example.Test", "manager@example.test"]));

        Assert.Equal(["candidate@example.test"], message.To.Mailboxes.Select(mailbox => mailbox.Address));
        Assert.Equal(["hr@example.test", "manager@example.test"], message.Cc.Mailboxes.Select(mailbox => mailbox.Address));
    }

    [Fact]
    public async Task MalformedParentIds_AreLeftOutInsteadOfBlockingTheSend()
    {
        var message = await SendAsync(new OutgoingEmail(
            "candidate@example.test",
            "Subject",
            "<p>Hi</p>",
            "Hi",
            Headers: new EmailHeaders(null, null, "<not an id>", "<> <also bad")));

        Assert.Null(message.InReplyTo);
        Assert.Empty(message.ReplyTo);
    }
}
