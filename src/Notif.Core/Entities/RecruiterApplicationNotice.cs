using SharedKernel;

namespace Notif.Core.Entities;

/// <summary>
/// One new application waiting for its recruiter's digest email. Written when application.submitted
/// arrives (one row per application, so a replayed event is counted once) and stamped
/// <see cref="DigestedAt"/> once a digest that lists it has been sent, or the recruiter cannot be mailed.
/// </summary>
public sealed class RecruiterApplicationNotice : Entity
{
    public const int JobTitleMaxLength = 300;

    public Guid ApplicationId { get; private set; }
    public Guid JobId { get; private set; }
    public string JobTitle { get; private set; } = string.Empty;
    public Guid RecruiterId { get; private set; }
    public DateTime SubmittedAt { get; private set; }
    public DateTime? DigestedAt { get; private set; }

    private RecruiterApplicationNotice() { }

    public RecruiterApplicationNotice(Guid applicationId, Guid jobId, string? jobTitle, Guid recruiterId, DateTime submittedAt)
    {
        if (applicationId == Guid.Empty)
            throw new ArgumentException("ApplicationId is required.", nameof(applicationId));
        if (recruiterId == Guid.Empty)
            throw new ArgumentException("RecruiterId is required.", nameof(recruiterId));

        var title = jobTitle?.Trim() ?? string.Empty;
        ApplicationId = applicationId;
        JobId = jobId;
        JobTitle = title.Length > JobTitleMaxLength ? title[..JobTitleMaxLength] : title;
        RecruiterId = recruiterId;
        SubmittedAt = submittedAt.Kind == DateTimeKind.Utc ? submittedAt : submittedAt.ToUniversalTime();
    }

    public void MarkDigested(DateTime atUtc) => DigestedAt = atUtc;
}
