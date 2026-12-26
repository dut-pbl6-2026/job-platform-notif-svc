namespace Notif.Core.Entities;

/// <summary>An address allowed to read, reply to and send mail into a thread.</summary>
public class EmailThreadParticipant
{
    public Guid ThreadId { get; private set; }
    public string Address { get; private set; } = "";

    private EmailThreadParticipant() { }

    public EmailThreadParticipant(Guid threadId, string address)
    {
        if (threadId == Guid.Empty)
            throw new ArgumentException("ThreadId is required.", nameof(threadId));
        ArgumentException.ThrowIfNullOrWhiteSpace(address);

        ThreadId = threadId;
        Address = address.Trim().ToLowerInvariant();
        if (Address.Length > EmailMessage.AddressMaxLength)
            throw new ArgumentException(
                $"Address cannot exceed {EmailMessage.AddressMaxLength} characters.", nameof(address));
    }
}
