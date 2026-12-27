using Notif.Core.Templates;
using Xunit;

namespace Notif.Tests;

public class EmailTemplatesTests
{
    [Fact]
    public void SubmittedToRecruiter_ContainsIdsAndLink()
    {
        var appId = Guid.NewGuid();
        var applicantId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var (subject, html, text) = EmailTemplates.SubmittedToRecruiter("Backend Dev", appId, applicantId, jobId);
        Assert.Contains("Backend Dev", subject);
        Assert.Contains(appId.ToString(), html);
        Assert.Contains($"/api/applications/{appId}", text);
    }

    [Fact]
    public void StatusChangedToApplicant_NormalizesStatus()
    {
        var (subject, html, _) = EmailTemplates.StatusChangedToApplicant("Backend Dev", "Accepted");
        Assert.Contains("accepted", subject);
        Assert.Contains("Backend Dev", html);
    }

    [Fact]
    public void StatusChangedToApplicant_Cancelled_SaysTheJobWasRemoved()
    {
        // app-svc cancels an open application when its job is deleted; it is not a decision on the candidate.
        var (subject, html, text) = EmailTemplates.StatusChangedToApplicant("Backend Dev", "Cancelled");

        Assert.Equal("The job Backend Dev is no longer available", subject);
        Assert.Contains("was removed by the employer", html);
        Assert.Contains("was removed by the employer", text);
        Assert.DoesNotContain("Good luck", text);
    }

    [Theory]
    [InlineData("Rejected")]
    [InlineData(" rejected ")]
    public void StatusChangedToApplicant_Rejected_ThanksTheCandidateInsteadOfWishingLuck(string status)
    {
        var (subject, html, text) = EmailTemplates.StatusChangedToApplicant("Backend Dev", status);

        Assert.Equal("Your application for Backend Dev has been rejected", subject);
        Assert.Contains("Thank you for taking the time to apply.", html);
        Assert.Contains("Thank you for taking the time to apply.", text);
        Assert.DoesNotContain("Good luck", html);
        Assert.DoesNotContain("Good luck", text);
    }

    [Theory]
    [InlineData("Reviewed")]
    [InlineData("Shortlisted")]
    [InlineData("Accepted")]
    public void StatusChangedToApplicant_StillInProgress_WishesLuck(string status)
    {
        var (_, html, text) = EmailTemplates.StatusChangedToApplicant("Backend Dev", status);

        Assert.Contains("Good luck with the next steps.", html);
        Assert.Contains("Good luck with the next steps.", text);
    }

    [Fact]
    public void SubmittedToRecruiter_EmptyTitle_FallsBack()
    {
        var (subject, _, _) = EmailTemplates.SubmittedToRecruiter("", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Assert.Contains("a job", subject);
    }

    [Fact]
    public void JobApprovedToRecruiter_ContainsTitleAndApproval()
    {
        var (subject, html, text) = EmailTemplates.JobApprovedToRecruiter("Acme", "Backend Dev");

        Assert.Contains("Backend Dev", subject);
        Assert.Contains("approved", subject);
        Assert.Contains("Backend Dev", html);
        Assert.Contains("Backend Dev", text);
    }

    [Fact]
    public void JobRejectedToRecruiter_IncludesReason()
    {
        var (subject, html, text) = EmailTemplates.JobRejectedToRecruiter("Acme", "Backend Dev", "Spam content");

        Assert.Contains("not approved", subject);
        Assert.Contains("Spam content", html);
        Assert.Contains("Spam content", text);
    }

    [Fact]
    public void JobRejectedToRecruiter_EmptyReason_FallsBack()
    {
        var (_, html, _) = EmailTemplates.JobRejectedToRecruiter("", "Backend Dev", "  ");

        Assert.Contains("No reason provided", html);
    }
}
