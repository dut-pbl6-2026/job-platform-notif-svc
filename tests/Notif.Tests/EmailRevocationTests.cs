using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Notif.Core.Email;
using Notif.Core.Entities;
using Xunit;

namespace Notif.Tests;

/// <summary>
/// Taking a recruiter off an application's thread.
/// Needs PostgreSQL: set TEST_POSTGRES or run one on localhost:5432.
/// </summary>
public class EmailRevocationTests : IAsyncLifetime
{
    private const string Candidate = "candidate@example.test";
    private const string Recruiter = "recruiter@example.test";
    private const string Reviewer = "reviewer@example.test";

    private readonly Guid _applicationId = Guid.NewGuid();
    private EmailTestHost _host = null!;
    private Guid _threadId;

    public async Task InitializeAsync()
    {
        _host = await EmailTestHost.StartAsync();
        _threadId = await _host.OpenThreadAsync(_applicationId, Candidate, Recruiter, Reviewer);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<HttpResponseMessage> RevokeAsync(object body, string? token = EmailTestHost.InternalToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/internal/email/participants/revoke")
        {
            Content = JsonContent.Create(body),
        };
        if (token is not null)
            request.Headers.Authorization = new("Bearer", token);
        return await _host.Client.SendAsync(request);
    }

    private async Task<int> RemovedAsync(params string[] emails)
    {
        var response = await RevokeAsync(new { applicationId = _applicationId, emails });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await EmailTestHost.ReadJsonAsync(response)).GetProperty("removed").GetInt32();
    }

    private async Task<List<string>> ParticipantsAsync()
    {
        await using var db = _host.Db();
        return await db.EmailThreadParticipants
            .Where(p => p.ThreadId == _threadId)
            .Select(p => p.Address)
            .OrderBy(a => a)
            .ToListAsync();
    }

    [Fact]
    public async Task ARevokedRecruiter_LosesEveryKindOfAccess()
    {
        var recruiter = _host.AddUser(Recruiter);

        Assert.Equal(1, await RemovedAsync("The Recruiter <RECRUITER@example.test>"));

        var list = await EmailTestHost.ReadJsonAsync(await _host.AsAsync(recruiter, HttpMethod.Get, "/threads"));
        Assert.Empty(list.GetProperty("items").EnumerateArray());
        var read = await _host.AsAsync(recruiter, HttpMethod.Get, $"/threads/{_threadId}");
        var reply = await _host.AsAsync(
            recruiter, HttpMethod.Post, $"/threads/{_threadId}/reply", new { text = "hi" });
        Assert.All([read, reply], r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));

        await _host.DeliverAsync(new
        {
            providerMessageId = "after-revoke",
            from = Recruiter,
            to = ReplyAlias.Create(_threadId, EmailTestHost.ReplyDomain),
            text = "still here?",
        });
        await using var db = _host.Db();
        Assert.False(await db.EmailMessages.AnyAsync(m => m.Direction == EmailDirection.Inbound));
        Assert.Equal([Candidate, Reviewer], await ParticipantsAsync());
    }

    [Fact]
    public async Task RevokingAgain_RemovesNothing()
    {
        Assert.Equal(2, await RemovedAsync(Recruiter, Reviewer, "never-there@example.test"));

        Assert.Equal(0, await RemovedAsync(Recruiter, Reviewer));
        Assert.Equal(0, await RemovedAsync());
    }

    [Fact]
    public async Task TheCandidate_IsNeverRemoved()
    {
        // A later send to someone else does not move who the thread was opened for.
        await _host.OpenThreadAsync(_applicationId, "interviewer@example.test");

        var removed = await RemovedAsync("Candidate@Example.Test", Recruiter, "interviewer@example.test");

        Assert.Equal(2, removed);
        Assert.Equal([Candidate, Reviewer], await ParticipantsAsync());
    }

    [Fact]
    public async Task AnApplicationWithoutAThread_RemovesNothing()
    {
        var response = await RevokeAsync(new { applicationId = Guid.NewGuid(), emails = new[] { Recruiter } });

        Assert.Equal("""{"removed":0}""", await response.Content.ReadAsStringAsync());
        Assert.Equal(3, (await ParticipantsAsync()).Count);
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData(null)]
    public async Task BadOrMissingToken_Returns401AndRemovesNothing(string? token)
    {
        var response = await RevokeAsync(
            new { applicationId = _applicationId, emails = new[] { Recruiter } }, token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(3, (await ParticipantsAsync()).Count);
    }

    public static TheoryData<Func<Guid, object>> InvalidRequests => new()
    {
        _ => new { emails = new[] { Recruiter } },
        _ => new { applicationId = Guid.Empty, emails = new[] { Recruiter } },
        id => new { applicationId = id },
        id => new { applicationId = id, emails = new[] { Recruiter, "nobody" } },
        id => new { applicationId = id, emails = Enumerable.Repeat(Recruiter, 501).ToArray() },
    };

    [Theory]
    [MemberData(nameof(InvalidRequests), DisableDiscoveryEnumeration = true)]
    public async Task InvalidRequest_Returns400AndRemovesNothing(Func<Guid, object> request)
    {
        var response = await RevokeAsync(request(_applicationId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(3, (await ParticipantsAsync()).Count);
    }
}
