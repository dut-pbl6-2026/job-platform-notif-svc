using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Notif.Core.Email;
using Notif.Core.Entities;
using Xunit;

namespace Notif.Tests;

/// <summary>
/// The participant inbox (MCP-NFR-05, EMAIL-06): visibility, replies and attachment downloads.
/// Needs PostgreSQL: set TEST_POSTGRES or run one on localhost:5432.
/// </summary>
public class EmailInboxEndpointTests : IAsyncLifetime
{
    private const string Candidate = "candidate@example.test";
    private const string Recruiter = "recruiter@example.test";
    private const string Reviewer = "reviewer@example.test";

    private EmailTestHost _host = null!;
    private Guid _threadId;
    private Guid _candidate;
    private Guid _recruiter;
    private Guid _stranger;
    private string _alias = "";

    public async Task InitializeAsync()
    {
        _host = await EmailTestHost.StartAsync();
        _candidate = _host.AddUser(Candidate);
        _recruiter = _host.AddUser("Recruiter@Example.Test");
        _stranger = _host.AddUser("stranger@example.test");
        _threadId = await _host.OpenThreadAsync(Guid.NewGuid(), Candidate, Recruiter);
        _alias = ReplyAlias.Create(_threadId, EmailTestHost.ReplyDomain);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private Task<HttpResponseMessage> ReceiveFromCandidateAsync(bool withAttachment = false) =>
        _host.DeliverAsync(new
        {
            providerMessageId = "provider-1",
            messageId = "<m1@example.test>",
            from = Candidate,
            to = _alias,
            subject = "Re: Interview",
            text = "My CV is attached.",
            attachments = withAttachment
                ? new[]
                {
                    new
                    {
                        fileName = "Lan CV.pdf",
                        contentType = "application/pdf",
                        contentBase64 = Convert.ToBase64String([1, 2, 3]),
                    },
                }
                : null,
        });

    private Task<HttpResponseMessage> ReplyAsync(Guid user, string text = "Thanks", string? key = null) =>
        _host.AsAsync(user, HttpMethod.Post, $"/threads/{_threadId}/reply", new { text, idempotencyKey = key });

    private async Task<JsonElement> ThreadAsync(Guid user)
    {
        var response = await _host.AsAsync(user, HttpMethod.Get, $"/threads/{_threadId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await EmailTestHost.ReadJsonAsync(response);
    }

    [Fact]
    public async Task ParticipantsSeeTheThread()
    {
        foreach (var user in new[] { _candidate, _recruiter })
        {
            var list = await EmailTestHost.ReadJsonAsync(await _host.AsAsync(user, HttpMethod.Get, "/threads"));
            var item = Assert.Single(list.GetProperty("items").EnumerateArray());
            Assert.Equal(_threadId, item.GetProperty("id").GetGuid());
            Assert.Equal(1, item.GetProperty("messageCount").GetInt32());
            Assert.Equal(Candidate, item.GetProperty("lastMessage").GetProperty("toAddress").GetString());
            Assert.Equal(1, list.GetProperty("total").GetInt32());

            var thread = await ThreadAsync(user);
            Assert.Equal(_alias, thread.GetProperty("replyAlias").GetString());
            var message = Assert.Single(thread.GetProperty("messages").EnumerateArray());
            // App-sent mail carries the configured sender's display name for recruiters.
            Assert.Equal("Vialo", message.GetProperty("fromName").GetString());
            Assert.Equal("Vialo", item.GetProperty("lastMessage").GetProperty("fromName").GetString());
        }
    }

    [Fact]
    public async Task CandidateRole_MasksOtherParticipantAddressesToReplyAlias()
    {
        var response = await _host.AsAsync(_candidate, HttpMethod.Get, $"/threads/{_threadId}", role: "User");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var thread = await EmailTestHost.ReadJsonAsync(response);
        var message = Assert.Single(thread.GetProperty("messages").EnumerateArray());
        Assert.Equal(_alias, message.GetProperty("fromAddress").GetString());
        Assert.Equal(JsonValueKind.Null, message.GetProperty("fromName").ValueKind);
        Assert.Equal(Candidate, message.GetProperty("toAddress").GetString());
        Assert.DoesNotContain(Recruiter, thread.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Admin")]
    public async Task NonParticipants_IncludingAdmins_SeeNothingAndCannotReply(string? role)
    {
        await ReceiveFromCandidateAsync(withAttachment: true);
        await using var db = _host.Db();
        var attachmentId = (await db.EmailAttachments.SingleAsync()).Id;

        var list = await EmailTestHost.ReadJsonAsync(
            await _host.AsAsync(_stranger, HttpMethod.Get, "/threads", role: role));
        Assert.Empty(list.GetProperty("items").EnumerateArray());
        Assert.Equal(0, list.GetProperty("total").GetInt32());

        var read = await _host.AsAsync(_stranger, HttpMethod.Get, $"/threads/{_threadId}", role: role);
        var reply = await _host.AsAsync(
            _stranger, HttpMethod.Post, $"/threads/{_threadId}/reply", new { text = "hi" }, role);
        var download = await _host.AsAsync(
            _stranger, HttpMethod.Get, $"/threads/{_threadId}/attachments/{attachmentId}", role: role);

        Assert.All([read, reply, download], r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        Assert.Single(await db.EmailOutboxMessages.ToListAsync());
    }

    [Fact]
    public async Task AnonymousCallers_AreRefused()
    {
        var list = await _host.AsAsync(null, HttpMethod.Get, "/threads");
        var read = await _host.AsAsync(null, HttpMethod.Get, $"/threads/{_threadId}");
        var reply = await _host.AsAsync(null, HttpMethod.Post, $"/threads/{_threadId}/reply", new { text = "hi" });
        var download = await _host.AsAsync(
            null, HttpMethod.Get, $"/threads/{_threadId}/attachments/{Guid.NewGuid()}");

        Assert.All([list, read, reply, download], r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
    }

    [Fact]
    public async Task Reply_IsQueuedToTheOthersWithThreadingHeaders()
    {
        await ReceiveFromCandidateAsync();

        var response = await ReplyAsync(_recruiter, "See <you>\nsoon");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await EmailTestHost.ReadJsonAsync(response);
        Assert.Equal(1, body.GetProperty("queued").GetInt32());

        await using var db = _host.Db();
        var message = await db.EmailMessages.SingleAsync(m => m.Id == body.GetProperty("messageId").GetGuid());
        Assert.Equal(Recruiter, message.FromAddress);
        Assert.Equal([Candidate], message.ToAddresses);
        Assert.Equal("<m1@example.test>", message.InReplyTo);
        Assert.EndsWith("<m1@example.test>", message.References, StringComparison.Ordinal);

        var outbox = await db.EmailOutboxMessages.SingleAsync(m => m.MessageId == message.MessageId);
        Assert.Equal(Candidate, outbox.ToAddress);
        Assert.Equal(_alias, outbox.ReplyTo);
        Assert.Equal("<m1@example.test>", outbox.InReplyTo);
        Assert.Equal(message.References, outbox.References);
        Assert.Equal("<p>See &lt;you&gt;<br>soon</p>", outbox.HtmlBody);
    }

    [Fact]
    public async Task SeveralRecipients_AreStoredSeparatelyAndCanAllAnswer()
    {
        var reviewer = _host.AddUser(Reviewer);
        await using var db = _host.Db();
        var applicationId = (await db.EmailThreads.SingleAsync()).ApplicationId;
        await _host.OpenThreadAsync(applicationId, Candidate, Reviewer);

        var response = await ReplyAsync(_candidate);

        Assert.Equal(2, (await EmailTestHost.ReadJsonAsync(response)).GetProperty("queued").GetInt32());
        var last = (await ThreadAsync(reviewer)).GetProperty("messages").EnumerateArray().Last();
        var to = last.GetProperty("toAddresses").EnumerateArray().Select(a => a.GetString()).Order().ToList();
        Assert.Equal([Recruiter, Reviewer], to);
        Assert.DoesNotContain(',', last.GetProperty("toAddress").GetString()!);

        var answer = await ReplyAsync(reviewer);
        Assert.Equal(2, (await EmailTestHost.ReadJsonAsync(answer)).GetProperty("queued").GetInt32());
    }

    [Fact]
    public async Task Reply_WithTheSameKey_IsSentOnce()
    {
        var first = await ReplyAsync(_recruiter, key: "draft-1");
        var replay = await ReplyAsync(_recruiter, key: "draft-1");
        var other = await ReplyAsync(_recruiter, key: "draft-2");

        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        Assert.NotEqual(await first.Content.ReadAsStringAsync(), await other.Content.ReadAsStringAsync());
        await using var db = _host.Db();
        Assert.Equal(3, await db.EmailOutboxMessages.CountAsync());
    }

    [Fact]
    public async Task Reply_KeysAreScopedToTheCaller()
    {
        var mine = await ReplyAsync(_recruiter, key: "draft-1");
        var theirs = await ReplyAsync(_candidate, key: "draft-1");

        Assert.NotEqual(await mine.Content.ReadAsStringAsync(), await theirs.Content.ReadAsStringAsync());
        await using var db = _host.Db();
        Assert.Equal(3, await db.EmailOutboxMessages.CountAsync());
    }

    [Fact]
    public async Task ConcurrentRepliesWithOneKey_AreSentOnce()
    {
        var responses = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => ReplyAsync(_recruiter, key: "draft-1")));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));
        var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadAsStringAsync()));
        Assert.Single(bodies.Distinct());
        await using var db = _host.Db();
        Assert.Equal(2, await db.EmailOutboxMessages.CountAsync());
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("ok", 201)]
    public async Task InvalidReply_Returns400(string text, int? keyLength)
    {
        var response = await ReplyAsync(
            _recruiter, text, keyLength is null ? null : new string('k', keyLength.Value));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Reply_WithNobodyElseInTheThread_Is409()
    {
        var alone = await _host.OpenThreadAsync(Guid.NewGuid(), Candidate);

        var response = await _host.AsAsync(
            _candidate, HttpMethod.Post, $"/threads/{alone}/reply", new { text = "hello" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task ParticipantsDownloadAttachments()
    {
        await ReceiveFromCandidateAsync(withAttachment: true);
        var attachment = (await ThreadAsync(_recruiter))
            .GetProperty("messages").EnumerateArray().Last()
            .GetProperty("attachments").EnumerateArray().Single();
        var id = attachment.GetProperty("id").GetGuid();

        var response = await _host.AsAsync(_recruiter, HttpMethod.Get, $"/threads/{_threadId}/attachments/{id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([1, 2, 3], await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("Lan CV.pdf", response.Content.Headers.ContentDisposition.FileNameStar);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Fact]
    public async Task AnAttachmentIsOnlyServedThroughItsOwnThread()
    {
        await ReceiveFromCandidateAsync(withAttachment: true);
        var ownThread = await _host.OpenThreadAsync(Guid.NewGuid(), "stranger@example.test");
        await using var db = _host.Db();
        var attachmentId = (await db.EmailAttachments.SingleAsync()).Id;

        var response = await _host.AsAsync(
            _stranger, HttpMethod.Get, $"/threads/{ownThread}/attachments/{attachmentId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
