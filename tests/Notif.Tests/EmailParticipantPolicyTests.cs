using Notif.Core.Email;
using Xunit;

namespace Notif.Tests;

public class EmailParticipantPolicyTests
{
    [Fact]
    public void Recipients_excludes_the_caller_alias_domain_and_duplicates()
    {
        var recipients = EmailParticipantPolicy.Recipients(
            [
                "candidate@example.test",
                "recruiter@example.test",
                "CANDIDATE@example.test",
                "app-11111111111111111111111111111111@reply.example.test",
                "system@reply.example.test",
                null,
            ],
            callerEmail: "recruiter@example.test",
            replyAlias: "app-11111111111111111111111111111111@reply.example.test");

        Assert.Equal(["candidate@example.test"], recipients);
    }

    [Fact]
    public void Recipients_is_empty_when_only_the_caller_and_the_alias_are_present()
    {
        Assert.Empty(EmailParticipantPolicy.Recipients(
            ["me@example.test", "app-1@reply.example.test"],
            "me@example.test",
            "app-1@reply.example.test"));
    }

    [Theory]
    [InlineData("Interview invite", "Re: Interview invite")]
    [InlineData("Re: Interview invite", "Re: Interview invite")]
    [InlineData("RE: Interview invite", "RE: Interview invite")]
    public void ReplySubject_prefixes_once(string subject, string expected)
    {
        Assert.Equal(expected, EmailParticipantPolicy.ReplySubject(subject));
    }
}
