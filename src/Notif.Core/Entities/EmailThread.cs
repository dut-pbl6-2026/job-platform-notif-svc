using SharedKernel;

namespace Notif.Core.Entities;

public class EmailThread : Entity
{
    public const int SubjectMaxLength = 256;
    public const int ReplyAliasMaxLength = 128;

    public Guid ApplicationId { get; private set; }
    public Guid? CompanyId { get; private set; }
    public string Subject { get; private set; } = "";
    public string ReplyAlias { get; private set; } = "";
    public DateTime LastMessageAt { get; private set; }

    private EmailThread() { }

    public EmailThread(Guid applicationId, string subject, string replyAlias)
    {
        if (applicationId == Guid.Empty)
            throw new ArgumentException("ApplicationId is required.", nameof(applicationId));

        ApplicationId = applicationId;
        Subject = Normalize(subject, SubjectMaxLength, nameof(subject));
        ReplyAlias = Normalize(replyAlias, ReplyAliasMaxLength, nameof(replyAlias)).ToLowerInvariant();
        LastMessageAt = DateTime.UtcNow;
    }

    public static EmailThread ForApplication(Guid applicationId, Guid? companyId, string subject, string replyDomain)
    {
        var id = Guid.NewGuid();
        return new EmailThread(applicationId, subject, Email.ReplyAlias.Create(id, replyDomain))
        {
            Id = id,
            CompanyId = companyId,
        };
    }

    public void AssignCompany(Guid? companyId)
    {
        if (CompanyId is null && companyId is not null)
        {
            CompanyId = companyId;
            Touch();
        }
    }

    public void RecordMessage(DateTime sentAtUtc)
    {
        if (sentAtUtc > LastMessageAt)
            LastMessageAt = sentAtUtc;
        Touch();
    }

    private static string Normalize(string value, int maxLength, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
            throw new ArgumentException($"Value cannot exceed {maxLength} characters.", parameter);
        return trimmed;
    }
}
